using System.Diagnostics;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>
/// Native mod module helper: compile a small C source to a shared library with the system C
/// compiler and inject it into a running process via ptrace remote dlopen.
/// </summary>
internal sealed class ModService
{
    private readonly object _gate = new();

    public JsonObject Compile(string source, string? name, string? extraFlags)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new BridgeException("Mod C source is empty.");
        if (source.Length > 256 * 1024)
            throw new BridgeException("Mod source is too large (max 256 KiB).");
        string compiler = FindCompiler() ?? throw new BridgeException("No C compiler found (install gcc or clang).");
        string modName = SanitizeName(name);
        string modId = Guid.NewGuid().ToString("N")[..12];
        string directory = Path.Combine(StoragePaths.DataRoot, "mods", modId);
        Directory.CreateDirectory(directory);
        string sourcePath = Path.Combine(directory, "mod.c");
        string soPath = Path.Combine(directory, modName + ".so");
        File.WriteAllText(sourcePath, source);

        var psi = new ProcessStartInfo(compiler)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-shared");
        psi.ArgumentList.Add("-fPIC");
        psi.ArgumentList.Add("-O2");
        psi.ArgumentList.Add("-Wall");
        if (!string.IsNullOrWhiteSpace(extraFlags))
        {
            foreach (string flag in extraFlags.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (flag.StartsWith("-", StringComparison.Ordinal))
                    psi.ArgumentList.Add(flag);
            }
        }
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(soPath);
        psi.ArgumentList.Add(sourcePath);

        using Process process = Process.Start(psi) ?? throw new BridgeException($"Failed to start compiler '{compiler}'.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort */ }
            throw new BridgeException("Compiler timed out after 30 seconds.");
        }
        bool success = process.ExitCode == 0 && File.Exists(soPath);
        string outputText = (stderr + (string.IsNullOrWhiteSpace(stdout) ? "" : "\n" + stdout)).Trim();
        if (!success && File.Exists(soPath))
        {
            try { File.Delete(soPath); }
            catch { /* best effort */ }
        }
        return new JsonObject
        {
            ["success"] = success,
            ["modId"] = modId,
            ["name"] = modName,
            ["sourcePath"] = sourcePath,
            ["path"] = success ? soPath : "",
            ["sizeBytes"] = success ? new FileInfo(soPath).Length : 0,
            ["compiler"] = compiler,
            ["exitCode"] = process.ExitCode,
            ["diagnostics"] = outputText,
            ["createdAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    public JsonObject Inject(int pid, string soPath)
    {
        if (pid <= 0)
            throw new BridgeException("Process id must be positive.");
        if (string.IsNullOrWhiteSpace(soPath))
            throw new BridgeException("Compiled .so path is required.");
        string fullPath = Path.GetFullPath(soPath.Trim());
        if (!File.Exists(fullPath))
            throw new BridgeException($"Shared library not found: {fullPath}");
        if (!fullPath.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            throw new BridgeException("Mod injection expects a .so shared library.");
        try
        {
            InjectResult result = PtraceDebugger.InjectSharedLibrary(pid, fullPath);
            return new JsonObject
            {
                ["injected"] = true,
                ["pid"] = result.Pid,
                ["libraryPath"] = result.LibraryPath,
                ["handle"] = $"0x{result.Handle:X}",
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or FileNotFoundException)
        {
            throw new BridgeException($"Could not inject module: {ex.Message}");
        }
    }

    public JsonObject ListMods()
    {
        string directory = Path.Combine(StoragePaths.DataRoot, "mods");
        var mods = new JsonArray();
        if (Directory.Exists(directory))
        {
            foreach (string modDir in Directory.EnumerateDirectories(directory).OrderByDescending(d => d))
            {
                foreach (string so in Directory.EnumerateFiles(modDir, "*.so"))
                {
                    var info = new FileInfo(so);
                    mods.Add(new JsonObject
                    {
                        ["modId"] = Path.GetFileName(modDir),
                        ["name"] = Path.GetFileNameWithoutExtension(so),
                        ["path"] = so,
                        ["sizeBytes"] = info.Length,
                        ["modifiedAtUtc"] = info.LastWriteTimeUtc.ToString("O"),
                    });
                }
            }
        }
        return new JsonObject { ["mods"] = mods };
    }

    private static string? FindCompiler()
    {
        foreach (string candidate in new[] { "gcc", "clang", "cc" })
        {
            try
            {
                var psi = new ProcessStartInfo(candidate)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("--version");
                using Process? process = Process.Start(psi);
                if (process is not null)
                {
                    process.WaitForExit(3000);
                    if (process.HasExited && process.ExitCode == 0)
                        return candidate;
                }
            }
            catch
            {
                // try next compiler
            }
        }
        return null;
    }

    private static string SanitizeName(string? name)
    {
        string value = string.IsNullOrWhiteSpace(name) ? "gamebench_mod" : name.Trim();
        char[] chars = value.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        string clean = new string(chars).Trim('_', '-');
        if (clean.Length == 0)
            clean = "gamebench_mod";
        return clean.Length > 48 ? clean[..48] : clean;
    }
}
