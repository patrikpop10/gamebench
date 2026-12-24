using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Anvil.Interop;

namespace GameBench.Engine;

public sealed record ProcessInfo(int Pid, string Name, string Cmdline, string Executable);

public sealed record MemoryRegion(long Start, long End, string Permissions, long Offset, string Path)
{
    public long Size => End - Start;
    public bool IsReadable => Permissions.Length > 0 && Permissions[0] == 'r';
    public bool IsWritable => Permissions.Length > 1 && Permissions[1] == 'w';
    public bool IsExecutable => Permissions.Length > 2 && Permissions[2] == 'x';
    public bool IsPrivate => Permissions.Length > 3 && Permissions[3] == 'p';
}

public sealed record ProcessSummary(
    int Pid,
    string Name,
    int TotalRegions,
    int ReadableRegions,
    int WritableRegions,
    int ExecutableRegions,
    long ReadableBytes);

/// <summary>
/// Linux process session: process discovery, /proc/&lt;pid&gt;/maps parsing and
/// process_vm_readv/writev memory access (resolved through Anvil's DynamicLibrary interop).
/// </summary>
public sealed class ProcessSession
{
    private static readonly Lazy<LibcApi> Libc = new(LibcApi.Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public int Pid { get; }
    public string Name { get; }
    public IReadOnlyList<MemoryRegion> Regions { get; }
    public IReadOnlyList<MemoryRegion> ReadableRegions { get; }
    public long ReadableBytes { get; }

    public ProcessSummary Summary => new(
        Pid,
        Name,
        Regions.Count,
        ReadableRegions.Count,
        Regions.Count(r => r.IsWritable),
        Regions.Count(r => r.IsExecutable),
        ReadableBytes);

    private ProcessSession(int pid, string name, List<MemoryRegion> regions)
    {
        Pid = pid;
        Name = name;
        Regions = regions;

        var readable = new List<MemoryRegion>(regions.Count);
        long readableBytes = 0;
        foreach (MemoryRegion region in regions)
        {
            if (!region.IsReadable || region.Size <= 0)
                continue;

            readable.Add(region);
            readableBytes += region.Size;
        }

        ReadableRegions = readable;
        ReadableBytes = readableBytes;
    }

    public static IReadOnlyList<ProcessInfo> ListProcesses()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("GameBench process discovery currently supports Linux only.");

        var processes = new List<ProcessInfo>();
        foreach (string directory in Directory.EnumerateDirectories("/proc"))
        {
            string pidText = Path.GetFileName(directory);
            if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                continue;

            try
            {
                string name = ReadProcessName(pid);
                (string cmdline, string executable) = ReadCommandLineInfo(pid);
                processes.Add(new ProcessInfo(pid, name, cmdline, executable));
            }
            catch (IOException)
            {
                // Process exited between enumeration and read.
            }
            catch (UnauthorizedAccessException)
            {
                // Not visible to this user; skip.
            }
        }

        processes.Sort(static (left, right) =>
        {
            int byName = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : left.Pid.CompareTo(right.Pid);
        });
        return processes;
    }

    public static ProcessSession Open(int pid)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("GameBench memory access currently supports Linux only.");

        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid), "Process id must be positive.");

        string mapsPath = $"/proc/{pid}/maps";
        List<MemoryRegion> regions;
        try
        {
            regions = ReadRegions(mapsPath);
        }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException($"Process {pid} does not exist.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new InvalidOperationException($"Process {pid} does not exist.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot read /proc/{pid}/maps: permission denied.");
        }

        string name;
        try
        {
            name = ReadProcessName(pid);
        }
        catch (Exception)
        {
            name = $"pid {pid}";
        }

        return new ProcessSession(pid, name, regions);
    }

    private static string ReadProcessName(int pid)
    {
        string path = $"/proc/{pid}/comm";
        string name = File.ReadAllText(path).Trim();
        return string.IsNullOrWhiteSpace(name) ? $"pid {pid}" : name;
    }

    private static (string Cmdline, string Executable) ReadCommandLineInfo(int pid)
    {
        string path = $"/proc/{pid}/cmdline";
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0)
            return ("", "");

        int firstNul = Array.IndexOf(bytes, (byte)0);
        int argv0Length = firstNul >= 0 ? firstNul : bytes.Length;
        string executable = System.Text.Encoding.UTF8.GetString(bytes, 0, argv0Length).Trim();

        string text = System.Text.Encoding.UTF8.GetString(bytes).Replace('\0', ' ').Trim();
        if (text.Length > 400)
            text = text[..397] + "...";
        return (text, executable);
    }

    /// <summary>Human-readable explanation for a failed process memory read (errno from libc).</summary>
    public static string DescribeMemoryAccessError(int pid, int errno)
    {
        // EPERM=1, EACCES=13: Linux yama ptrace_scope=1 blocks attaching to non-child processes.
        if (errno is 1 or 13)
        {
            return $"Could not read memory of process {pid}: permission denied (errno {errno}). " +
                   "Linux yama ptrace_scope=1 only allows reading child processes. " +
                   "Allow same-user attach with: sudo sysctl kernel.yama.ptrace_scope=0 " +
                   "(restore with =1 afterwards), or grant CAP_SYS_PTRACE: " +
                   "sudo setcap cap_sys_ptrace+ep $(command -v gamebench).";
        }

        if (errno == 3)
            return $"Process {pid} no longer exists (it may have exited).";

        return $"Could not read any readable memory from process {pid} (errno {errno}). " +
               "Check permissions (same user, kernel.yama.ptrace_scope, or CAP_SYS_PTRACE).";
    }

    private static List<MemoryRegion> ReadRegions(string mapsPath)
    {
        var regions = new List<MemoryRegion>(64);
        foreach (string line in File.ReadLines(mapsPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            int index = 0;
            string range = NextToken(line, ref index);
            string permissions = NextToken(line, ref index);
            string offsetToken = NextToken(line, ref index);
            _ = NextToken(line, ref index); // dev
            _ = NextToken(line, ref index); // inode
            while (index < line.Length && line[index] == ' ')
                index++;
            string path = index < line.Length ? line[index..].Trim() : "";

            int dash = range.IndexOf('-');
            if (dash <= 0 || dash >= range.Length - 1)
                continue;

            if (!long.TryParse(range.AsSpan(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long start))
                continue;
            if (!long.TryParse(range.AsSpan(dash + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long end))
                continue;
            if (end <= start || permissions.Length < 4)
                continue;

            long offset = 0;
            if (!string.IsNullOrEmpty(offsetToken))
                _ = long.TryParse(offsetToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out offset);

            regions.Add(new MemoryRegion(start, end, permissions, offset, path));
        }

        return regions;
    }

    private static string NextToken(string line, ref int index)
    {
        while (index < line.Length && line[index] == ' ')
            index++;

        int start = index;
        while (index < line.Length && line[index] != ' ')
            index++;

        return index > start ? line[start..index] : "";
    }

    /// <summary>Reads up to destination.Length bytes; returns false if nothing could be read.</summary>
    public bool TryReadMemory(long address, Span<byte> destination, out int bytesRead) =>
        TryReadMemory(address, destination, out bytesRead, out _);

    /// <summary>Like the 3-arg overload; <paramref name="error"/> receives errno on failure.</summary>
    public bool TryReadMemory(long address, Span<byte> destination, out int bytesRead, out int error)
    {
        bytesRead = 0;
        error = 0;
        if (address <= 0 || destination.IsEmpty)
            return destination.IsEmpty;

        LibcApi api = Libc.Value;
        int total = 0;
        unsafe
        {
            fixed (byte* buffer = destination)
            {
                while (total < destination.Length)
                {
                    int remaining = destination.Length - total;
                    var local = new IoVec
                    {
                        Base = (nint)(buffer + total),
                        Length = (nuint)remaining,
                    };
                    var remote = new IoVec
                    {
                        Base = (nint)(address + total),
                        Length = (nuint)remaining,
                    };

                    nint read = api.ProcessVmReadv(Pid, &local, 1, &remote, 1);
                    if (read < 0)
                    {
                        error = api.Errno;
                        bytesRead = total;
                        return total > 0;
                    }

                    if (read == 0)
                        break;

                    total += (int)read;
                }
            }
        }

        bytesRead = total;
        return total > 0;
    }

    public int ReadMemory(long address, Span<byte> destination)
    {
        if (!TryReadMemory(address, destination, out int bytesRead) || bytesRead != destination.Length)
        {
            unsafe
            {
                throw new IOException(
                    $"Could not read {destination.Length} bytes at 0x{address:X} from process {Pid} " +
                    $"(got {bytesRead}, errno={Libc.Value.Errno}).");
            }
        }

        return bytesRead;
    }

    /// <summary>Writes source bytes into the target process; returns false unless all bytes were written.</summary>
    public bool TryWriteMemory(long address, ReadOnlySpan<byte> source, out int bytesWritten)
    {
        bytesWritten = 0;
        if (address <= 0)
            return false;
        if (source.IsEmpty)
            return true;

        LibcApi api = Libc.Value;
        int total = 0;
        unsafe
        {
            fixed (byte* buffer = source)
            {
                while (total < source.Length)
                {
                    int remaining = source.Length - total;
                    var local = new IoVec
                    {
                        Base = (nint)(buffer + total),
                        Length = (nuint)remaining,
                    };
                    var remote = new IoVec
                    {
                        Base = (nint)(address + total),
                        Length = (nuint)remaining,
                    };

                    nint written = api.ProcessVmWritev(Pid, &local, 1, &remote, 1);
                    if (written < 0)
                    {
                        bytesWritten = total;
                        return false;
                    }

                    if (written == 0)
                        break;

                    total += (int)written;
                }
            }
        }

        bytesWritten = total;
        return total == source.Length;
    }

    public void WriteMemory(long address, ReadOnlySpan<byte> source)
    {
        if (!TryWriteMemory(address, source, out int written))
        {
            unsafe
            {
                throw new IOException(
                    $"Could not write {source.Length} bytes at 0x{address:X} in process {Pid} " +
                    $"(wrote {written}, errno={Libc.Value.Errno}).");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public nint Base;
        public nuint Length;
    }

    private sealed unsafe class LibcApi
    {
        private readonly DynamicLibrary _library;
        private readonly delegate* unmanaged[Cdecl]<int, IoVec*, nuint, IoVec*, nuint, nuint, nint> _processVmReadv;
        private readonly delegate* unmanaged[Cdecl]<int, IoVec*, nuint, IoVec*, nuint, nuint, nint> _processVmWritev;
        private readonly delegate* unmanaged[Cdecl]<int*> _errnoLocation;

        private LibcApi(DynamicLibrary library)
        {
            _library = library;
            _processVmReadv = (delegate* unmanaged[Cdecl]<int, IoVec*, nuint, IoVec*, nuint, nuint, nint>)
                library.GetSymbol("process_vm_readv");
            _processVmWritev = (delegate* unmanaged[Cdecl]<int, IoVec*, nuint, IoVec*, nuint, nuint, nint>)
                library.GetSymbol("process_vm_writev");
            _errnoLocation = (delegate* unmanaged[Cdecl]<int*>)library.GetSymbol("__errno_location");
        }

        public static LibcApi Load()
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("GameBench process memory access currently supports Linux only.");

            DynamicLibrary? libc = null;
            foreach (string name in new[] { "libc.so.6", "libc.so" })
            {
                if (DynamicLibrary.TryOpen(name, out DynamicLibrary? opened) && opened is not null)
                {
                    libc = opened;
                    break;
                }
            }

            if (libc is null)
                throw new DllNotFoundException("Could not open libc for process_vm_readv/process_vm_writev interop.");

            try
            {
                return new LibcApi(libc);
            }
            catch
            {
                libc.Dispose();
                throw;
            }
        }

        public nint ProcessVmReadv(int pid, IoVec* local, nuint localCount, IoVec* remote, nuint remoteCount) =>
            _processVmReadv(pid, local, localCount, remote, remoteCount, 0);

        public nint ProcessVmWritev(int pid, IoVec* local, nuint localCount, IoVec* remote, nuint remoteCount) =>
            _processVmWritev(pid, local, localCount, remote, remoteCount, 0);

        public int Errno => *_errnoLocation();
    }
}
