using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Anvil.Interop;
using GameBench.Engine;

namespace GameBench.Engine;

public sealed record DebugRegisters(
    ulong Rip,
    ulong Rsp,
    ulong Rbp,
    ulong Rax,
    ulong Rbx,
    ulong Rcx,
    ulong Rdx,
    ulong Rsi,
    ulong Rdi,
    ulong R8,
    ulong R9,
    ulong R10,
    ulong R11,
    ulong R12,
    ulong R13,
    ulong R14,
    ulong R15,
    ulong Eflags);

public sealed record DebugStopInfo(
    bool Running,
    bool Exited,
    int Signal,
    string Reason,
    ulong? BreakpointAddress,
    ulong? WatchpointAddress,
    DebugRegisters? Registers);

public sealed record InjectResult(int Pid, string LibraryPath, ulong Handle);

/// <summary>
/// ptrace-backed x86-64 debugger primitives and high-level software-breakpoint / hardware-watchpoint
/// session helpers. Linux only, single-thread tracee focus for the lite milestone.
/// </summary>
public sealed class PtraceDebugger : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    public struct UserRegs
    {
        public ulong R15, R14, R13, R12, Rbp, Rbx, R11, R10, R9, R8;
        public ulong Rax, Rcx, Rdx, Rsi, Rdi, OrigRax, Rip, Cs, Eflags, Rsp, Ss;
        public ulong FsBase, GsBase, Ds, Es, Fs, Gs;

        public DebugRegisters ToPublic() => new(
            Rip, Rsp, Rbp, Rax, Rbx, Rcx, Rdx, Rsi, Rdi, R8, R9, R10, R11, R12, R13, R14, R15, Eflags);
    }

    private const int PtracePeekData = 2;
    private const int PtracePokeData = 5;
    private const int PtraceCont = 7;
    private const int PtraceSingleStep = 9;
    private const int PtraceGetRegs = 12;
    private const int PtraceSetRegs = 13;
    private const int PtraceAttach = 16;
    private const int PtraceDetach = 17;
    private const int PtracePeekUser = 3;
    private const int PtracePokeUser = 6;
    private const int SignalStop = 19;
    private const int SignalTrap = 5;
    private const int WaitNoHang = 1;
    internal const int OffsetDebugReg0 = 848;
    internal const int OffsetDebugReg6 = 896;
    internal const int OffsetDebugReg7 = 904;

    private static readonly Lazy<LibcApi> Libc = new(LibcApi.Load, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly LibcApi _api;
    private bool _disposed;

    public int Pid { get; }

    private PtraceDebugger(int pid, LibcApi api)
    {
        Pid = pid;
        _api = api;
    }

    public static unsafe PtraceDebugger Attach(int pid)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("GameBench native debugging currently supports Linux only.");
        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid));
        LibcApi api = Libc.Value;
        if (api.Ptrace(PtraceAttach, pid, 0, 0) != 0)
        {
            int errno = api.Errno;
            throw new IOException($"Could not attach debugger to process {pid} (errno={errno}). " +
                                  ProcessSession.DescribeMemoryAccessError(pid, errno));
        }

        int status = 0;
        int waited = api.WaitPid(pid, &status, 0);
        if (waited != pid)
        {
            int errno = api.Errno;
            api.Ptrace(PtraceDetach, pid, 0, 0);
            throw new IOException($"Could not wait for attached process {pid} (errno={errno}).");
        }
        return new PtraceDebugger(pid, api);
    }

    public unsafe UserRegs ReadRegisters()
    {
        UserRegs regs = default;
        if (_api.Ptrace(PtraceGetRegs, Pid, 0, (nint)(&regs)) != 0)
            throw new IOException($"PTRACE_GETREGS failed for process {Pid} (errno={_api.Errno}).");
        return regs;
    }

    public unsafe void WriteRegisters(in UserRegs regs)
    {
        UserRegs copy = regs;
        if (_api.Ptrace(PtraceSetRegs, Pid, 0, (nint)(&copy)) != 0)
            throw new IOException($"PTRACE_SETREGS failed for process {Pid} (errno={_api.Errno}).");
    }

    public unsafe byte[] GetSiginfo()
    {
        byte* buffer = stackalloc byte[128];
        long result = _api.Ptrace(0x4202, Pid, 0, (nint)buffer); // PTRACE_GETSIGINFO
        if (result != 0)
            return [];
        return new ReadOnlySpan<byte>(buffer, 128).ToArray();
    }

    public long PeekUser(int offset)
    {
        nint result = (nint)_api.Ptrace(PtracePeekUser, Pid, offset, 0);
        return result;
    }

    public void PokeUser(int offset, ulong value)
    {
        if (_api.Ptrace(PtracePokeUser, Pid, offset, unchecked((nint)value)) != 0)
            throw new IOException($"PTRACE_POKEUSER offset {offset} failed for process {Pid} (errno={_api.Errno}).");
    }

    public byte[] ReadBytes(ulong address, int length)
    {
        byte[] result = new byte[length];
        ulong cursor = address;
        int index = 0;
        while (index < length)
        {
            ulong aligned = cursor & ~7UL;
            int baseOffset = (int)(cursor - aligned);
            long word = _api.Ptrace(PtracePeekData, Pid, unchecked((nint)aligned), 0);
            byte[] bytes = BitConverter.GetBytes(unchecked((ulong)word));
            int take = Math.Min(8 - baseOffset, length - index);
            Array.Copy(bytes, baseOffset, result, index, take);
            index += take;
            cursor += (ulong)take;
        }
        return result;
    }

    public void WriteBytes(ulong address, ReadOnlySpan<byte> data)
    {
        int index = 0;
        while (index < data.Length)
        {
            ulong cursor = address + (ulong)index;
            ulong aligned = cursor & ~7UL;
            int baseOffset = (int)(cursor - aligned);
            long word = _api.Ptrace(PtracePeekData, Pid, unchecked((nint)aligned), 0);
            byte[] bytes = BitConverter.GetBytes(unchecked((ulong)word));
            int take = Math.Min(8 - baseOffset, data.Length - index);
            for (int i = 0; i < take; i++)
                bytes[baseOffset + i] = data[index + i];
            ulong modified = BitConverter.ToUInt64(bytes);
            if (_api.Ptrace(PtracePokeData, Pid, unchecked((nint)aligned), unchecked((nint)modified)) != 0)
                throw new IOException($"PTRACE_POKEDATA at 0x{address + (ulong)index:X} failed for process {Pid} (errno={_api.Errno}).");
            index += take;
        }
    }

    public void Continue(int signal = 0)
    {
        if (_api.Ptrace(PtraceCont, Pid, 0, signal) != 0)
            throw new IOException($"PTRACE_CONT failed for process {Pid} (errno={_api.Errno}).");
    }

    public void SingleStep(int signal = 0)
    {
        if (_api.Ptrace(PtraceSingleStep, Pid, 0, signal) != 0)
            throw new IOException($"PTRACE_SINGLESTEP failed for process {Pid} (errno={_api.Errno}).");
    }

    public void SendSignal(int signal)
    {
        _api.Kill(Pid, signal);
    }

    public PtraceWait? Wait(int timeoutMs)
    {
        unsafe
        {
            if (timeoutMs <= 0)
            {
                int status = 0;
                int waited = _api.WaitPid(Pid, &status, 0);
                if (waited < 0)
                {
                    return new PtraceWait(true, false, 0, -1);
                }
                return ParseStatus(status);
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                int status = 0;
                int waited = _api.WaitPid(Pid, &status, WaitNoHang);
                if (waited == Pid)
                    return ParseStatus(status);
                if (waited < 0)
                {
                    int errno = _api.Errno;
                    if (errno == 10) // ECHILD: not our tracee / already gone
                        return new PtraceWait(true, false, 0, -1);
                    return new PtraceWait(false, false, 0, errno);
                }
                if (Environment.TickCount64 >= deadline)
                    return null;
                Thread.Sleep(2);
            }
        }
    }

    public void Detach(int signal = 0)
    {
        if (_api.Ptrace(PtraceDetach, Pid, 0, signal) != 0)
            throw new IOException($"PTRACE_DETACH failed for process {Pid} (errno={_api.Errno}).");
    }

    private static PtraceWait ParseStatus(int status)
    {
        int low = status & 0x7F;
        if (low == 0x7F)
        {
            int signal = (status >> 8) & 0xFF;
            int evt = (status >> 16) & 0xFFFF;
            return new PtraceWait(false, true, signal, 0, evt);
        }
        if (low == 0)
            return new PtraceWait(true, false, 0, (status >> 8) & 0xFF);
        return new PtraceWait(true, false, low, 0);
    }

    /// <summary>
    /// Attaches, invokes libc dlopen(path, RTLD_NOW) in the stopped tracee (x86-64 SysV),
    /// restores the trap/registers, and detaches. Best-effort, single-thread friendly.
    /// </summary>
    public static InjectResult InjectSharedLibrary(int pid, string libraryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        string fullPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Shared library not found: {fullPath}", fullPath);

        ProcessSession session = ProcessSession.Open(pid);
        MemoryRegion? libcRegion = session.Regions
            .Where(region => !string.IsNullOrEmpty(region.Path) &&
                             Path.GetFileName(region.Path).StartsWith("libc.so", StringComparison.Ordinal))
            .OrderBy(region => region.Offset)
            .FirstOrDefault();
        if (libcRegion is null)
            throw new InvalidOperationException($"Could not locate libc.so mapping for process {pid}.");
        string libcPath = libcRegion.Path;
        ulong libcBase = unchecked((ulong)(libcRegion.Start - libcRegion.Offset));
        using ElfBinary libcElf = ElfBinary.Open(libcPath);
        NativeSymbolInfo? dlopenSymbol = libcElf.Symbols.FirstOrDefault(symbol =>
            symbol.IsDefined && symbol.Name == "dlopen" && symbol.Type == "func") ??
            libcElf.Symbols.FirstOrDefault(symbol =>
                symbol.IsDefined && symbol.Name.StartsWith("dlopen", StringComparison.Ordinal) && symbol.Type == "func");
        if (dlopenSymbol is null)
            throw new InvalidOperationException("Could not resolve dlopen in the target process libc.");
        ulong dlopenAddress = libcBase + dlopenSymbol.Address;

        PtraceDebugger debugger = Attach(pid);
        bool detachSucceeded = false;
        UserRegs saved = debugger.ReadRegisters();
        ulong trapAddress = saved.Rip;
        if (trapAddress == 0)
            throw new InvalidOperationException("Tracee RIP is null; cannot place an injection return trap.");
        byte savedTrapByte = debugger.ReadBytes(trapAddress, 1)[0];
        ulong pathAddress = (saved.Rsp - 0x800) & ~0xFUL;
        byte[] pathBytes = System.Text.Encoding.UTF8.GetBytes(fullPath + "\0");
        ulong callRsp = ((pathAddress - 0x40) & ~0xFUL) - 8; // entry RSP % 16 == 8 (return address on stack)
        byte[] returnBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(returnBytes, trapAddress);
        try
        {
            debugger.WriteBytes(pathAddress, pathBytes);
            debugger.WriteBytes(callRsp, returnBytes);
            debugger.WriteBytes(trapAddress, [0xCC]);

            UserRegs callRegs = saved;
            callRegs.Rip = dlopenAddress;
            callRegs.Rdi = pathAddress;
            callRegs.Rsi = 2; // RTLD_NOW
            callRegs.Rsp = callRsp;
            // Prevent the kernel's syscall-restart quirk (tracee was stopped after a blocked read)
            // from rewinding our new RIP by 2 bytes on resume.
            callRegs.OrigRax = ulong.MaxValue;
            debugger.WriteRegisters(callRegs);
            UserRegs verifyRegs = debugger.ReadRegisters();
            debugger.Continue();
            PtraceWait? stop = debugger.Wait(5000);
            if (stop is null)
                throw new TimeoutException("Timed out waiting for remote dlopen to return.");
            if (!stop.Value.Stopped || stop.Value.Signal != SignalTrap)
            {
                UserRegs fault = debugger.ReadRegisters();
                byte[] siginfo = debugger.GetSiginfo();
                int siCode = siginfo.Length >= 12 ? BitConverter.ToInt32(siginfo, 8) : 0;
                ulong siAddr = siginfo.Length >= 24 ? BitConverter.ToUInt64(siginfo, 16) : 0;
                throw new IOException(
                    $"Remote dlopen call stopped unexpectedly (signal={stop.Value.Signal}, exited={stop.Value.Exited}, siCode={siCode}, siAddr=0x{siAddr:X}, " +
                    $"dlopen=0x{dlopenAddress:X}, base=0x{libcBase:X}, trap=0x{trapAddress:X}, path=0x{pathAddress:X}, " +
                    $"rsp=0x{callRsp:X}, verifyRip=0x{verifyRegs.Rip:X}, verifyRsp=0x{verifyRegs.Rsp:X}, rip=0x{fault.Rip:X}, rdi=0x{fault.Rdi:X}, rax=0x{fault.Rax:X}).");
            }
            UserRegs afterCall = debugger.ReadRegisters();
            ulong handle = afterCall.Rax;
            debugger.WriteBytes(trapAddress, [savedTrapByte]);
            debugger.WriteRegisters(saved);
            debugger.Detach();
            detachSucceeded = true;
            return new InjectResult(pid, fullPath, handle);
        }
        finally
        {
            if (!detachSucceeded)
            {
                try
                {
                    debugger.WriteBytes(trapAddress, [savedTrapByte]);
                    debugger.WriteRegisters(saved);
                    debugger.Detach();
                }
                catch
                {
                    // best effort cleanup
                }
            }
            debugger.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
    }

    public readonly struct PtraceWait
    {
        public bool Exited { get; }
        public bool Stopped { get; }
        public int Signal { get; }
        public int ExitCode { get; }
        public int Event { get; }

        public PtraceWait(bool exited, bool stopped, int signal, int exitCode, int @event = 0)
        {
            Exited = exited;
            Stopped = stopped;
            Signal = signal;
            ExitCode = exitCode;
            Event = @event;
        }
    }

    private sealed unsafe class LibcApi
    {
        private readonly DynamicLibrary _library;
        private readonly delegate* unmanaged[Cdecl]<int, int, nint, nint, long> _ptrace;
        private readonly delegate* unmanaged[Cdecl]<int, int*, int, int> _waitPid;
        private readonly delegate* unmanaged[Cdecl]<int, int, int> _kill;
        private readonly delegate* unmanaged[Cdecl]<int*> _errnoLocation;

        private LibcApi(DynamicLibrary library)
        {
            _library = library;
            _ptrace = (delegate* unmanaged[Cdecl]<int, int, nint, nint, long>)library.GetSymbol("ptrace");
            _waitPid = (delegate* unmanaged[Cdecl]<int, int*, int, int>)library.GetSymbol("waitpid");
            _kill = (delegate* unmanaged[Cdecl]<int, int, int>)library.GetSymbol("kill");
            _errnoLocation = (delegate* unmanaged[Cdecl]<int*>)library.GetSymbol("__errno_location");
        }

        public static LibcApi Load()
        {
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
                throw new DllNotFoundException("Could not open libc for ptrace interop.");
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

        public long Ptrace(int request, int pid, nint address, nint data) => _ptrace(request, pid, address, data);
        public int WaitPid(int pid, int* status, int options) => _waitPid(pid, status, options);
        public int Kill(int pid, int signal) => _kill(pid, signal);
        public int Errno => *_errnoLocation();
    }
}

/// <summary>High-level debug session with managed software breakpoints, hardware watchpoint and step/continue.</summary>
public sealed class NativeDebugSession : IDisposable
{
    private readonly PtraceDebugger _debugger;
    private readonly Dictionary<ulong, byte> _breakpoints = [];
    private bool _running;
    private bool _disposed;
    private ulong? _pendingBreakpoint;
    private bool _watchpointActive;
    private ulong _watchpointAddress;

    public int Pid => _debugger.Pid;

    private NativeDebugSession(PtraceDebugger debugger)
    {
        _debugger = debugger;
    }

    public static NativeDebugSession Attach(int pid)
    {
        PtraceDebugger debugger = PtraceDebugger.Attach(pid);
        return new NativeDebugSession(debugger);
    }

    public DebugRegisters Registers() => _debugger.ReadRegisters().ToPublic();

    public void SetBreakpoint(ulong address)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeDebugSession));
        if (_breakpoints.ContainsKey(address))
            return;
        byte original = _debugger.ReadBytes(address, 1)[0];
        _breakpoints[address] = original;
        _debugger.WriteBytes(address, [0xCC]);
    }

    public bool RemoveBreakpoint(ulong address)
    {
        if (!_breakpoints.Remove(address, out byte original))
            return false;
        _debugger.WriteBytes(address, [original]);
        if (_pendingBreakpoint == address)
            _pendingBreakpoint = null;
        return true;
    }

    public void SetWatchpoint(ulong address, int length = 4)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeDebugSession));
        int lengthCode = length switch
        {
            1 => 0,
            2 => 1,
            8 => 2,
            4 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(length), "Watchpoint length must be 1, 2, 4 or 8."),
        };
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg0, address);
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg6, 0);
        ulong dr7 = 1UL | (1UL << 16) | ((ulong)lengthCode << 18); // local enable L0, write, length
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg7, dr7);
        _watchpointActive = true;
        _watchpointAddress = address;
    }

    public void RemoveWatchpoint()
    {
        if (!_watchpointActive)
            return;
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg7, 0);
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg0, 0);
        _debugger.PokeUser(PtraceDebugger.OffsetDebugReg6, 0);
        _watchpointActive = false;
    }

    public DebugStopInfo Continue(int timeoutMs = 2000)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeDebugSession));
        DebugStopInfo? stepOver = CompletePendingBreakpointStep();
        if (stepOver is not null)
            return stepOver;
        _debugger.Continue();
        _running = true;
        PtraceDebugger.PtraceWait? wait = _debugger.Wait(timeoutMs);
        if (wait is null)
            return new DebugStopInfo(true, false, 0, "running", null, null, null);
        _running = false;
        return HandleWait(wait.Value, "trap");
    }

    public DebugStopInfo SingleStep(int timeoutMs = 2000)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeDebugSession));
        DebugStopInfo? stepOver = CompletePendingBreakpointStep();
        if (stepOver is not null)
            return stepOver;
        _debugger.SingleStep();
        _running = true;
        PtraceDebugger.PtraceWait? wait = _debugger.Wait(timeoutMs);
        if (wait is null)
            return new DebugStopInfo(true, false, 0, "running", null, null, null);
        _running = false;
        return HandleWait(wait.Value, "single-step");
    }

    public DebugStopInfo Wait(int timeoutMs = 2000)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeDebugSession));
        PtraceDebugger.PtraceWait? wait = _debugger.Wait(timeoutMs);
        if (wait is null)
            return new DebugStopInfo(true, false, 0, "running", null, null, null);
        _running = false;
        return HandleWait(wait.Value, "trap");
    }

    private DebugStopInfo? CompletePendingBreakpointStep()
    {
        if (_pendingBreakpoint is not ulong bp || !_breakpoints.TryGetValue(bp, out byte original))
            return null;
        _pendingBreakpoint = null;
        PtraceDebugger.UserRegs regs = _debugger.ReadRegisters();
        if (regs.Rip != bp)
        {
            regs.Rip = bp;
            _debugger.WriteRegisters(regs);
        }
        _debugger.WriteBytes(bp, [original]);
        _debugger.SingleStep();
        PtraceDebugger.PtraceWait? stepWait = _debugger.Wait(2000);
        if (stepWait is null)
            return new DebugStopInfo(true, false, 0, "running", null, null, null);
        _debugger.WriteBytes(bp, [0xCC]);
        if (stepWait.Value.Exited)
        {
            _running = false;
            return new DebugStopInfo(false, true, stepWait.Value.Signal, "exited", null, null, null);
        }
        _running = false;
        DebugRegisters afterStep = _debugger.ReadRegisters().ToPublic();
        return new DebugStopInfo(false, false, stepWait.Value.Signal, "single-step", bp, null, afterStep);
    }

    private DebugStopInfo HandleWait(PtraceDebugger.PtraceWait wait, string trapReason)
    {
        if (wait.Exited)
            return new DebugStopInfo(false, true, wait.Signal, "exited", null, null, null);
        DebugRegisters regs = _debugger.ReadRegisters().ToPublic();
        if (wait.Signal == 5) // SIGTRAP
        {
            ulong previous = regs.Rip - 1;
            if (_breakpoints.ContainsKey(previous))
            {
                byte opcode = _debugger.ReadBytes(previous, 1)[0];
                if (opcode == 0xCC)
                {
                    // Rewind RIP to the breakpoint instruction; original byte is restored on next step/continue.
                    PtraceDebugger.UserRegs raw = _debugger.ReadRegisters();
                    raw.Rip = previous;
                    _debugger.WriteRegisters(raw);
                    _pendingBreakpoint = previous;
                    regs = raw.ToPublic();
                    return new DebugStopInfo(false, false, wait.Signal, "breakpoint", previous, null, regs);
                }
            }

            if (_watchpointActive)
            {
                long dr6 = _debugger.PeekUser(896);
                if ((dr6 & 0xF) != 0)
                {
                    _debugger.PokeUser(896, 0);
                    return new DebugStopInfo(false, false, wait.Signal, "watchpoint", null, _watchpointAddress, regs);
                }
            }
            return new DebugStopInfo(false, false, wait.Signal, trapReason, null, null, regs);
        }
        return new DebugStopInfo(false, false, wait.Signal, "signal", null, null, regs);
    }

    public void StopAndDetach()
    {
        if (_disposed) return;
        try
        {
            if (_running)
            {
                _debugger.SendSignal(19); // SIGSTOP
                _debugger.Wait(1500);
                _running = false;
            }
            foreach (KeyValuePair<ulong, byte> pair in _breakpoints)
            {
                try { _debugger.WriteBytes(pair.Key, [pair.Value]); }
                catch { /* best effort */ }
            }
            _breakpoints.Clear();
            _pendingBreakpoint = null;
            try { RemoveWatchpoint(); }
            catch { /* best effort */ }
            _debugger.Detach();
        }
        finally
        {
            _debugger.Dispose();
            _disposed = true;
        }
    }

    public void Dispose() => StopAndDetach();
}
