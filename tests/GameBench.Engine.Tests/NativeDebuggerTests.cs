using System.Diagnostics;
using GameBench.Engine;
using Xunit;

namespace GameBench.Engine.Tests;

public class NativeDebuggerTests
{
    [Fact]
    public void BreakpointStepRegistersAndDetach_WorkOnFixtureProcess()
    {
        using FixtureProcess fixture = new();
        using NativeBinary binary = NativeBinary.Open(NativeFixtureBuilder.ProcessPath);
        ulong addAddress = binary.GetFunctions("add", 0, 20)
            .First(f => f.Name == "add").Address;

        using NativeDebugSession session = NativeDebugSession.Attach(fixture.Process.Id);
        DebugRegisters initial = session.Registers();
        Assert.NotEqual(0UL, initial.Rip);

        session.SetBreakpoint(addAddress);
        fixture.Process.StandardInput.WriteLine("CALL_ADD 6 7");
        DebugStopInfo stop = session.Continue(timeoutMs: 3000);
        Assert.False(stop.Running);
        Assert.False(stop.Exited);
        Assert.Equal("breakpoint", stop.Reason);
        Assert.Equal(addAddress, stop.BreakpointAddress);
        Assert.NotNull(stop.Registers);
        Assert.Equal(addAddress, stop.Registers!.Rip);
        Assert.Equal(6UL, stop.Registers.Rdi);
        Assert.Equal(7UL, stop.Registers.Rsi);

        DebugStopInfo stepped = session.SingleStep(timeoutMs: 3000);
        Assert.Equal("single-step", stepped.Reason);
        Assert.NotNull(stepped.Registers);
        Assert.Equal(addAddress + 1, stepped.Registers!.Rip);

        Assert.True(session.RemoveBreakpoint(addAddress));
        DebugStopInfo running = session.Continue(timeoutMs: 100);
        Assert.True(running.Running);
        session.StopAndDetach();

        string? result = ReadLineWithTimeout(fixture.Process.StandardOutput, 3000);
        Assert.Equal("RESULT 13", result);
    }

    [Fact]
    public void HardwareWatchpoint_StopsOnGlobalWrite()
    {
        using FixtureProcess fixture = new();
        using NativeBinary binary = NativeBinary.Open(NativeFixtureBuilder.ProcessPath);
        ulong counterAddress = binary.Symbols.First(s => s.Name == "g_counter").Address;

        using NativeDebugSession session = NativeDebugSession.Attach(fixture.Process.Id);
        session.SetWatchpoint(counterAddress, 4);
        fixture.Process.StandardInput.WriteLine("WRITE_GLOBAL 99");
        DebugStopInfo stop = session.Continue(timeoutMs: 3000);
        Assert.Equal("watchpoint", stop.Reason);
        Assert.Equal(counterAddress, stop.WatchpointAddress);
        Assert.NotNull(stop.Registers);

        session.RemoveWatchpoint();
        DebugStopInfo running = session.Continue(timeoutMs: 100);
        Assert.True(running.Running);
        session.StopAndDetach();

        Assert.Equal("OK", ReadLineWithTimeout(fixture.Process.StandardOutput, 3000));
        fixture.Process.StandardInput.WriteLine("CALL_READ_GLOBAL");
        Assert.Equal("RESULT 99", ReadLineWithTimeout(fixture.Process.StandardOutput, 3000));
    }

    [Fact]
    public void InjectSharedLibrary_RunsConstructorInFixtureProcess()
    {
        using FixtureProcess fixture = new();
        string marker = Path.Combine(Path.GetTempPath(), "gamebench-inject-" + Guid.NewGuid().ToString("N") + ".marker");
        string source = Path.Combine(Path.GetTempPath(), "gamebench-mod-" + Guid.NewGuid().ToString("N") + ".c");
        string escaped = marker.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        File.WriteAllText(source,
            "#include <stdio.h>\n" +
            "__attribute__((constructor)) static void gamebench_init(void) {\n" +
            $"    FILE *f = fopen(\"{escaped}\", \"w\");\n" +
            "    if (f) { fputs(\"loaded\", f); fclose(f); }\n" +
            "}\n");
        try
        {
            string module = NativeFixtureBuilder.CompileSharedC(source, "gamebench_test_mod.so");
            InjectResult injected = PtraceDebugger.InjectSharedLibrary(fixture.Process.Id, module);
            Assert.Equal(fixture.Process.Id, injected.Pid);
            Assert.Equal(Path.GetFullPath(module), injected.LibraryPath);
            Assert.NotEqual(0UL, injected.Handle);

            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(marker) && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            Assert.True(File.Exists(marker), "Injected module constructor did not create the marker file.");
            Assert.Equal("loaded", File.ReadAllText(marker));

            fixture.Process.StandardInput.WriteLine("PING");
            Assert.Equal("PONG", ReadLineWithTimeout(fixture.Process.StandardOutput, 3000));
        }
        finally
        {
            File.Delete(source);
            File.Delete(marker);
        }
    }

    private static string? ReadLineWithTimeout(StreamReader reader, int timeoutMs)
    {
        Task<string?> task = reader.ReadLineAsync();
        if (!task.Wait(timeoutMs))
            throw new TimeoutException("Timed out reading fixture output.");
        return task.Result;
    }

    private sealed class FixtureProcess : IDisposable
    {
        public Process Process { get; }

        public FixtureProcess()
        {
            var psi = new ProcessStartInfo(NativeFixtureBuilder.ProcessPath)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            Process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start native_process fixture.");
            string? ready = ReadLineWithTimeout(Process.StandardOutput, 3000);
            if (ready is null || !ready.StartsWith("READY ", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected fixture output: {ready}");
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(1000);
                }
            }
            catch
            {
                // best effort
            }
            finally
            {
                Process.Dispose();
            }
        }
    }
}
