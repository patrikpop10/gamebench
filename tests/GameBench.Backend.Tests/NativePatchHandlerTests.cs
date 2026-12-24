using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;
using Xunit;

namespace GameBench.Backend.Tests;

public class NativePatchHandlerTests
{
    [Fact]
    public void AssembleElfPatch_RunPatchedBinary_Revert_RestoresOriginal()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string workDir = Path.Combine(Path.GetTempPath(), "gamebench-native-patch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string target = Path.Combine(workDir, "native_process");
        File.Copy(NativeFixtureCompiler.ProcessPath, target);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(target, File.GetUnixFileMode(NativeFixtureCompiler.ProcessPath));
        try
        {
            byte[] originalFile = File.ReadAllBytes(target);
            using NativeBinary binary = NativeBinary.Open(target);
            ulong addAddress = binary.GetFunctions("add", 0, 20).First(f => f.Name == "add").Address;
            string addressHex = $"0x{addAddress:X}";

            JsonObject assembled = OkData("native.assemble", new JsonObject
            {
                ["source"] = "mov eax, 42\nret",
                ["address"] = addressHex,
            });
            Assert.True(assembled["success"]!.GetValue<bool>());
            Assert.Equal("b82a000000c3", assembled["bytesHex"]!.GetValue<string>());

            JsonObject applied = OkData("native.patch.elf.apply", new JsonObject
            {
                ["path"] = target,
                ["address"] = addressHex,
                ["source"] = "mov eax, 42\nret",
                ["assembler"] = true,
                ["note"] = "return 42",
            });
            string patchId = applied["id"]!.GetValue<string>();
            Assert.True(applied["active"]!.GetValue<bool>());
            Assert.Equal("elf", applied["target"]!.GetValue<string>());
            Assert.Equal("return 42", applied["note"]!.GetValue<string>());
            Assert.True(File.Exists(applied["backupPath"]!.GetValue<string>()));
            Assert.NotEqual(Convert.ToHexString(originalFile), Convert.ToHexString(File.ReadAllBytes(target)));

            using (FixtureProcess patched = new(target, "serve"))
            {
                patched.Process.StandardInput.WriteLine("CALL_ADD 2 3");
                Assert.Equal("RESULT 42", ReadLine(patched.Process));
            }

            // Simulate a crash-truncated journal tail: corrupt line is ignored when listing.
            string journalPath = Path.Combine(dataDir.StoragePath, "patches", "native-journal.jsonl");
            File.AppendAllText(journalPath, "{partial-json\n");
            JsonObject listed = OkData("native.patch.list", new JsonObject { ["path"] = target });
            Assert.Contains(listed["patches"]!.AsArray(), node => node?["id"]?.GetValue<string>() == patchId);

            JsonObject reverted = OkData("native.patch.elf.revert", new JsonObject { ["patchId"] = patchId });
            Assert.True(reverted["reverted"]!.GetValue<bool>());
            Assert.Equal(originalFile, File.ReadAllBytes(target));
            ErrorResponse("native.patch.elf.revert", new JsonObject { ["patchId"] = patchId }, "already reverted");

            using (FixtureProcess restored = new(target, "serve"))
            {
                restored.Process.StandardInput.WriteLine("CALL_ADD 2 3");
                Assert.Equal("RESULT 5", ReadLine(restored.Process));
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void LivePatchAndModInject_WorkOnFixtureProcess()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using FixtureProcess fixture = new(NativeFixtureCompiler.ProcessPath, "serve");
        using NativeBinary binary = NativeBinary.Open(NativeFixtureCompiler.ProcessPath);
        ulong addAddress = binary.GetFunctions("add", 0, 20).First(f => f.Name == "add").Address;

        JsonObject applied = OkData("native.patch.process.apply", new JsonObject
        {
            ["pid"] = fixture.Process.Id,
            ["address"] = $"0x{addAddress:X}",
            ["source"] = "mov eax, 77\nret",
            ["assembler"] = true,
            ["note"] = "live 77",
        });
        string patchId = applied["id"]!.GetValue<string>();
        Assert.Equal("process", applied["target"]!.GetValue<string>());
        fixture.Process.StandardInput.WriteLine("CALL_ADD 1 2");
        Assert.Equal("RESULT 77", ReadLine(fixture.Process));

        JsonObject reverted = OkData("native.patch.process.revert", new JsonObject { ["patchId"] = patchId });
        Assert.True(reverted["reverted"]!.GetValue<bool>());
        fixture.Process.StandardInput.WriteLine("CALL_ADD 1 2");
        Assert.Equal("RESULT 3", ReadLine(fixture.Process));

        string marker = Path.Combine(Path.GetTempPath(), "gamebench-backend-mod-" + Guid.NewGuid().ToString("N") + ".marker");
        string escaped = marker.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        string source =
            "#include <stdio.h>\n" +
            "__attribute__((constructor)) static void backend_mod_init(void) {\n" +
            $"    FILE *f = fopen(\"{escaped}\", \"w\");\n" +
            "    if (f) { fputs(\"compiled-and-injected\", f); fclose(f); }\n" +
            "}\n";
        try
        {
            JsonObject compiled = OkData("mod.compile", new JsonObject
            {
                ["name"] = "test mod",
                ["source"] = source,
            });
            Assert.True(compiled["success"]!.GetValue<bool>(), compiled.ToJsonString());
            string modPath = compiled["path"]!.GetValue<string>();
            Assert.True(File.Exists(modPath));
            Assert.EndsWith(".so", modPath);

            JsonObject injected = OkData("mod.inject", new JsonObject
            {
                ["pid"] = fixture.Process.Id,
                ["path"] = modPath,
            });
            Assert.True(injected["injected"]!.GetValue<bool>());
            Assert.Equal(modPath, injected["libraryPath"]!.GetValue<string>());

            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(marker) && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            Assert.True(File.Exists(marker), "Injected backend mod constructor did not run.");
            Assert.Equal("compiled-and-injected", File.ReadAllText(marker));

            fixture.Process.StandardInput.WriteLine("PING");
            Assert.Equal("PONG", ReadLine(fixture.Process));

            JsonObject mods = OkData("mod.list");
            Assert.NotEmpty(mods["mods"]!.AsArray());
        }
        finally
        {
            try { File.Delete(marker); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void NativeDebugHandlers_AttachBreakpointContinueRegistersDetach()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using FixtureProcess fixture = new(NativeFixtureCompiler.ProcessPath, "serve");
        using NativeBinary binary = NativeBinary.Open(NativeFixtureCompiler.ProcessPath);
        ulong addAddress = binary.GetFunctions("add", 0, 20).First(f => f.Name == "add").Address;

        JsonObject attached = OkData("native.debug.attach", new JsonObject { ["pid"] = fixture.Process.Id });
        string sessionId = attached["sessionId"]!.GetValue<string>();
        Assert.NotEqual("0x0", attached["registers"]!["rip"]!.GetValue<string>());

        JsonObject bp = OkData("native.debug.setBreakpoint", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["address"] = $"0x{addAddress:X}",
        });
        Assert.True(bp["set"]!.GetValue<bool>());

        fixture.Process.StandardInput.WriteLine("CALL_ADD 6 7");
        JsonObject stop = OkData("native.debug.continue", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["timeoutMs"] = 3000,
        });
        Assert.Equal("breakpoint", stop["reason"]!.GetValue<string>());
        Assert.Equal($"0x{addAddress:X}", stop["breakpointAddress"]!.GetValue<string>());
        Assert.Equal($"0x{addAddress:X}", stop["registers"]!["rip"]!.GetValue<string>());
        Assert.Equal("0x6", stop["registers"]!["rdi"]!.GetValue<string>());
        Assert.Equal("0x7", stop["registers"]!["rsi"]!.GetValue<string>());

        OkData("native.debug.detach", new JsonObject { ["sessionId"] = sessionId });
        Assert.Equal("RESULT 13", ReadLine(fixture.Process));

        ErrorResponse("native.debug.registers", new JsonObject { ["sessionId"] = sessionId }, "Unknown debug session");
    }

    private static JsonObject OkData(string method, JsonObject? parameters = null)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.True(envelope["ok"]?.GetValue<bool>() == true,
            $"Expected ok for {method}, got: {envelope.ToJsonString()}");
        return envelope["data"] as JsonObject ?? new JsonObject();
    }

    private static void ErrorResponse(string method, JsonObject? parameters, string expectedFragment)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.False(envelope["ok"]?.GetValue<bool>() == true,
            $"Expected error for {method}, got: {envelope.ToJsonString()}");
        string error = envelope["error"]?.GetValue<string>() ?? "";
        Assert.Contains(expectedFragment, error, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject Invoke(string method, JsonObject? parameters = null)
    {
        var request = new JsonObject { ["method"] = method };
        if (parameters is not null)
            request["params"] = parameters;
        string response = BridgeRuntime.ProcessRequest(request.ToJsonString());
        return JsonNode.Parse(response)!.AsObject();
    }

    private static string ReadLine(Process process)
    {
        Task<string?> line = process.StandardOutput.ReadLineAsync();
        if (!line.Wait(5000))
            throw new TimeoutException("Timed out reading native fixture output.");
        return line.Result ?? "";
    }

    private sealed class FixtureProcess : IDisposable
    {
        public Process Process { get; }

        public FixtureProcess(string path, string argument)
        {
            var psi = new ProcessStartInfo(path)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(argument);
            Process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start native_process fixture.");
            string? ready = Process.StandardOutput.ReadLine();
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
            catch { /* best effort */ }
            finally { Process.Dispose(); }
        }
    }

    private sealed class TempDataDir : IDisposable
    {
        private readonly string? _previous;
        public string StoragePath { get; }

        public TempDataDir()
        {
            _previous = Environment.GetEnvironmentVariable("GAMEBENCH_DATA_DIR");
            StoragePath = Path.Combine(Path.GetTempPath(), "gamebench-native-data-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(StoragePath);
            Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", StoragePath);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", _previous);
            try { Directory.Delete(StoragePath, recursive: true); } catch { /* best effort */ }
        }
    }
}
