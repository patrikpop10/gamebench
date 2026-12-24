using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;
using Xunit;

namespace GameBench.Backend.Tests;

public class PeHandlerTests
{
    [Fact]
    public void PeLoadAndPatchRevert_RoundTrip()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string workDir = Path.Combine(Path.GetTempPath(), "gamebench-pe-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string target = Path.Combine(workDir, "pe_fixture.exe");
        File.Copy(NativeFixtureCompiler.PePath, target);
        try
        {
            byte[] original = File.ReadAllBytes(target);
            JsonObject loaded = OkData("pe.load", new JsonObject { ["path"] = target });
            string peId = loaded["peId"]!.GetValue<string>();
            JsonObject info = loaded["info"]!.AsObject();
            Assert.Equal("PE32+", info["format"]!.GetValue<string>());
            Assert.Equal("x86-64", info["machine"]!.GetValue<string>());
            Assert.Equal("0x140000000", info["imageBase"]!.GetValue<string>());
            Assert.True(info["sectionCount"]!.GetValue<int>() >= 2);
            Assert.Contains(info["sections"]!.AsArray(), s => s?["name"]?.GetValue<string>() == ".text" && s?["executable"]?.GetValue<bool>() == true);
            Assert.Contains(info["exports"]!.AsArray(), e => e?["name"]?.GetValue<string>() == "add");
            Assert.Contains(info["strings"]!.AsArray(), s => s?["value"]?.GetValue<string>() == "GameBench PE fixture");
            Assert.NotEmpty(info["entryInstructions"]!.AsArray());

            string addVa = info["exports"]!.AsArray()
                .First(e => e?["name"]?.GetValue<string>() == "add")!["va"]!.GetValue<string>();
            JsonObject applied = OkData("native.patch.pe.apply", new JsonObject
            {
                ["path"] = target,
                ["address"] = addVa,
                ["source"] = "mov eax, 55\nret",
                ["assembler"] = true,
                ["note"] = "pe return 55",
            });
            string patchId = applied["id"]!.GetValue<string>();
            Assert.Equal("pe", applied["target"]!.GetValue<string>());
            Assert.True(applied["active"]!.GetValue<bool>());
            Assert.True(File.Exists(applied["backupPath"]!.GetValue<string>()));

            using (PeBinary patched = PeBinary.Open(target))
            {
                ulong va = Convert.ToUInt64(addVa[2..], 16);
                Assert.Equal("b837000000c3", Convert.ToHexString(patched.ReadBytes(va, 6)).ToLowerInvariant());
            }

            JsonObject listed = OkData("native.patch.list", new JsonObject { ["path"] = target });
            Assert.Contains(listed["patches"]!.AsArray(), p => p?["id"]?.GetValue<string>() == patchId);

            JsonObject reverted = OkData("native.patch.pe.revert", new JsonObject { ["patchId"] = patchId });
            Assert.True(reverted["reverted"]!.GetValue<bool>());
            Assert.Equal(original, File.ReadAllBytes(target));
            ErrorResponse("native.patch.pe.revert", new JsonObject { ["patchId"] = patchId }, "already reverted");

            OkData("pe.close", new JsonObject { ["peId"] = peId });
            JsonObject secondClose = OkData("pe.close", new JsonObject { ["peId"] = peId });
            Assert.False(secondClose["closed"]!.GetValue<bool>());
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void PeLoad_InvalidFiles_ReturnErrors()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        ErrorResponse("pe.load", new JsonObject { ["path"] = "/tmp/definitely-missing-gamebench.exe" }, "not found");
        string text = Path.Combine(Path.GetTempPath(), "gamebench-pe-text-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllText(text, "not a PE");
        try
        {
            ErrorResponse("pe.load", new JsonObject { ["path"] = text }, "Could not open PE");
        }
        finally
        {
            File.Delete(text);
        }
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

    private sealed class TempDataDir : IDisposable
    {
        private readonly string? _previous;
        public TempDataDir()
        {
            _previous = Environment.GetEnvironmentVariable("GAMEBENCH_DATA_DIR");
            string path = Path.Combine(Path.GetTempPath(), "gamebench-pe-data-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", path);
        }
        public void Dispose() => Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", _previous);
    }
}
