using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

internal sealed record DiscoveredBinary(
    string Path,
    string Name,
    string RelativePath,
    string Source,
    string Kind,
    bool IsManaged,
    long SizeBytes);

/// <summary>
/// Process-aware binary discovery for the Decompiler tab: resolves a running game's executable,
/// scans its game directory / *_Data/Managed folders and /proc/&lt;pid&gt;/maps for DLL/EXE/native
/// runtime files, and probes which ones are actually managed .NET assemblies.
/// </summary>
internal static class BinaryDiscovery
{
    private const int MaxCandidates = 400;

    public static JsonObject Discover(int pid)
    {
        ProcessSession session;
        try
        {
            session = ProcessSession.Open(pid);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            throw new BridgeException(ex.Message);
        }

        string executable = TryResolveLink($"/proc/{pid}/exe") ?? "";
        if (string.IsNullOrEmpty(executable))
        {
            try
            {
                ProcessInfo? info = ProcessSession.ListProcesses().FirstOrDefault(p => p.Pid == pid);
                if (info is not null && Path.IsPathRooted(info.Executable))
                    executable = info.Executable;
            }
            catch
            {
                // best-effort fallback when /proc/<pid>/exe is unreadable
            }
        }

        string workingDirectory = TryResolveLink($"/proc/{pid}/cwd") ?? "";
        string gameDirectory = "";
        if (!string.IsNullOrEmpty(executable) && File.Exists(executable))
            gameDirectory = Path.GetDirectoryName(executable) ?? "";
        else if (!string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory))
            gameDirectory = workingDirectory;

        string exeName = Path.GetFileName(executable.TrimEnd('/'));
        if (string.IsNullOrEmpty(exeName))
        {
            try
            {
                ProcessInfo? info = ProcessSession.ListProcesses().FirstOrDefault(p => p.Pid == pid);
                exeName = Path.GetFileName((info?.Executable ?? "").TrimEnd('/'));
            }
            catch
            {
                // ignore
            }
        }

        string displayName = ScannerService.BuildDisplayName(session.Name, exeName);
        string kind;
        try
        {
            ProcessInfo? info = ProcessSession.ListProcesses().FirstOrDefault(p => p.Pid == pid);
            kind = ScannerService.ClassifyProcess(session.Name, exeName, info?.Cmdline ?? "");
        }
        catch
        {
            kind = "process";
        }

        (List<DiscoveredBinary> candidates, bool il2cppLikely, string? managedDirectory) =
            CollectCandidates(executable, gameDirectory, session.Regions);

        var candidateArray = new JsonArray();
        foreach (DiscoveredBinary candidate in candidates)
        {
            candidateArray.Add(new JsonObject
            {
                ["path"] = candidate.Path,
                ["name"] = candidate.Name,
                ["relativePath"] = candidate.RelativePath,
                ["source"] = candidate.Source,
                ["kind"] = candidate.Kind,
                ["isManaged"] = candidate.IsManaged,
                ["isElf"] = IsElfFile(candidate.Path),
                ["isPe"] = IsPeFile(candidate.Path),
                ["sizeBytes"] = candidate.SizeBytes,
            });
        }

        int managedCount = candidates.Count(c => c.IsManaged);
        return new JsonObject
        {
            ["pid"] = pid,
            ["name"] = session.Name,
            ["displayName"] = displayName,
            ["kind"] = kind,
            ["executable"] = executable,
            ["workingDirectory"] = workingDirectory,
            ["gameDirectory"] = gameDirectory,
            ["managedDirectory"] = managedDirectory ?? "",
            ["il2cppLikely"] = il2cppLikely,
            ["managedCount"] = managedCount,
            ["nativeCount"] = candidates.Count - managedCount,
            ["candidates"] = candidateArray,
        };
    }

    internal static (List<DiscoveredBinary> Candidates, bool Il2CppLikely, string? ManagedDirectory) CollectCandidates(
        string executable,
        string gameDirectory,
        IReadOnlyList<MemoryRegion> regions)
    {
        var found = new Dictionary<string, (string Source, long SizeBytes)>(StringComparer.Ordinal);
        string normalizedGameDir = "";
        if (!string.IsNullOrEmpty(gameDirectory) && Directory.Exists(gameDirectory))
            normalizedGameDir = Path.GetFullPath(gameDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        void Add(string? rawPath, string source)
        {
            if (found.Count >= MaxCandidates || string.IsNullOrWhiteSpace(rawPath))
                return;
            string clean = rawPath.Trim();
            if (clean.EndsWith(" (deleted)", StringComparison.Ordinal))
                clean = clean[..^" (deleted)".Length];
            if (!Path.IsPathRooted(clean))
                return;
            try
            {
                string full = Path.GetFullPath(clean);
                if (!File.Exists(full) || found.ContainsKey(full))
                    return;
                found[full] = (source, new FileInfo(full).Length);
            }
            catch
            {
                // skip unreadable/permission-denied map paths
            }
        }

        // 1. The process executable itself (under Linux this is usually a native ELF launcher; on
        //    Windows/Proton it may be a managed .exe).
        if (!string.IsNullOrEmpty(executable) && File.Exists(executable))
            Add(executable, "process executable");

        // 2. Managed assemblies from the game's Managed folder(s), game assemblies first.
        bool il2cppLikely = HasIl2CppMarker(normalizedGameDir);
        string? managedDirectory = FindManagedDirectory(gameDirectory, ref il2cppLikely);
        if (!string.IsNullOrEmpty(managedDirectory) && Directory.Exists(managedDirectory))
        {
            try
            {
                IEnumerable<string> files = Directory.EnumerateFiles(managedDirectory, "*.dll", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(managedDirectory, "*.exe", SearchOption.AllDirectories))
                    .OrderBy(GameAssemblyRank)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                    Add(file, "managed folder");
            }
            catch
            {
                // ignore unreadable managed directory entries
            }
        }

        // 3. DLL/EXE files mapped into the running process (Chrome/Mono/CoreCLR may mmap them).
        foreach (MemoryRegion region in regions)
        {
            string? path = NormalizeMappedPath(region.Path);
            if (path is null)
                continue;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".dll" or ".exe")
                Add(path, "process mapping");
        }

        // 4. Game-folder top-level DLL/EXE files and native runtime libraries (GameAssembly.so etc).
        if (!string.IsNullOrEmpty(gameDirectory) && Directory.Exists(gameDirectory))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(gameDirectory)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    string extension = Path.GetExtension(file).ToLowerInvariant();
                    if (extension is ".dll" or ".exe")
                        Add(file, "game folder");
                }

                foreach (string file in Directory.EnumerateFiles(gameDirectory, "*.so")
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    Add(file, "game folder (native)");
                }
            }
            catch
            {
                // ignore unreadable game folder entries
            }
        }

        // 5. Other native mappings under the game directory (for example GameAssembly.so).
        foreach (MemoryRegion region in regions)
        {
            string? path = NormalizeMappedPath(region.Path);
            if (path is null)
                continue;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".so" && IsUnderDirectory(path, normalizedGameDir))
                Add(path, "process mapping (native)");
        }

        var candidates = new List<DiscoveredBinary>(found.Count);
        foreach (KeyValuePair<string, (string Source, long SizeBytes)> pair in found)
        {
            string path = pair.Key;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            bool isManaged = false;
            if (extension is ".dll" or ".exe" || string.IsNullOrEmpty(extension))
                isManaged = ProbeManaged(path);

            string relativePath = "";
            if (!string.IsNullOrEmpty(normalizedGameDir) && path.StartsWith(normalizedGameDir, StringComparison.Ordinal))
                relativePath = path[normalizedGameDir.Length..];
            else if (!string.IsNullOrEmpty(normalizedGameDir) &&
                     string.Equals(path, normalizedGameDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
                relativePath = Path.GetFileName(path);

            candidates.Add(new DiscoveredBinary(
                path,
                Path.GetFileName(path),
                relativePath,
                pair.Value.Source,
                isManaged ? "managed" : "native",
                isManaged,
                pair.Value.SizeBytes));
        }

        return (candidates, il2cppLikely, managedDirectory);
    }

    internal static bool IsElfFile(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return stream.Read(magic) == 4 &&
                   magic[0] == 0x7F && magic[1] == (byte)'E' && magic[2] == (byte)'L' && magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPeFile(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[2];
            return stream.Read(magic) == 2 && magic[0] == (byte)'M' && magic[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    private static bool ProbeManaged(string path)
    {
        try
        {
            using ManagedAssembly assembly = ManagedAssembly.Open(path);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static string? NormalizeMappedPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string path = raw.Trim();
        if (path.EndsWith(" (deleted)", StringComparison.Ordinal))
            path = path[..^" (deleted)".Length];
        if (!Path.IsPathRooted(path))
            return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindManagedDirectory(string gameDirectory, ref bool il2cppLikely)
    {
        if (string.IsNullOrEmpty(gameDirectory) || !Directory.Exists(gameDirectory))
            return null;

        string? managed = null;
        string direct = Path.Combine(gameDirectory, "Managed");
        if (Directory.Exists(direct))
            managed = direct;

        try
        {
            foreach (string child in Directory.EnumerateDirectories(gameDirectory))
            {
                string name = Path.GetFileName(child);
                if (!name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Directory.Exists(Path.Combine(child, "il2cpp_data")))
                    il2cppLikely = true;

                if (managed is null)
                {
                    string candidate = Path.Combine(child, "Managed");
                    if (Directory.Exists(candidate))
                        managed = candidate;
                }
            }
        }
        catch
        {
            // ignore unreadable child directories
        }

        return managed;
    }

    private static bool HasIl2CppMarker(string normalizedGameDir)
    {
        if (string.IsNullOrEmpty(normalizedGameDir))
            return false;
        if (File.Exists(Path.Combine(normalizedGameDir, "GameAssembly.so")))
            return true;
        try
        {
            string baseDir = normalizedGameDir.TrimEnd(Path.DirectorySeparatorChar);
            foreach (string child in Directory.EnumerateDirectories(baseDir))
            {
                if (Path.GetFileName(child).EndsWith("_Data", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(Path.Combine(child, "il2cpp_data")))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignore
        }
        return false;
    }

    private static int GameAssemblyRank(string path)
    {
        string name = Path.GetFileName(path);
        if (name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (name.Equals("Assembly-CSharp-firstpass.dll", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (name.StartsWith("Assembly-", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 3;
    }

    private static bool IsUnderDirectory(string path, string normalizedDirectoryWithSeparator)
    {
        if (string.IsNullOrEmpty(normalizedDirectoryWithSeparator))
            return false;
        return path.StartsWith(normalizedDirectoryWithSeparator, StringComparison.Ordinal);
    }

    private static string? TryResolveLink(string procPath)
    {
        try
        {
            FileSystemInfo? target = new FileInfo(procPath).ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null && (File.Exists(target.FullName) || Directory.Exists(target.FullName)))
                return target.FullName;
        }
        catch
        {
            // permission denied or process exited
        }
        return null;
    }
}
