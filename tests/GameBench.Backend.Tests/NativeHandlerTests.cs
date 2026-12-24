using System.Text.Json.Nodes;
using TauriCSharpBridge;
using Xunit;

namespace GameBench.Backend.Tests;

public class NativeHandlerTests
{
    [Fact]
    public void NativeLoadFunctionsFunctionStringsClose_RoundTrip()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string fixture = NativeFixtureCompiler.Path;

        JsonObject loaded = OkData("native.load", new JsonObject { ["path"] = fixture });
        string binaryId = loaded["binaryId"]!.GetValue<string>();
        JsonObject info = loaded["info"]!.AsObject();
        Assert.Equal("native_fixture", info["fileName"]!.GetValue<string>());
        Assert.Equal("x86-64", info["machine"]!.GetValue<string>());
        Assert.Equal("executable", info["elfType"]!.GetValue<string>());
        Assert.NotEqual("0x0", info["entryPoint"]!.GetValue<string>());
        Assert.True(info["sectionCount"]!.GetValue<int>() > 5);
        Assert.True(info["functionCount"]!.GetValue<int>() >= 6);
        Assert.True(info["stringCount"]!.GetValue<int>() >= 1);
        Assert.Contains(
            info["imports"]!.AsArray(),
            import => import?["name"]?.GetValue<string>() == "puts" &&
                      !string.IsNullOrEmpty(import?["stubAddress"]?.GetValue<string>()));

        JsonObject chosen = OkData("native.functions", new JsonObject
        {
            ["binaryId"] = binaryId,
            ["filter"] = "choose",
            ["offset"] = 0,
            ["limit"] = 50,
        });
        Assert.Equal(1, chosen["total"]!.GetValue<int>());
        JsonObject chooseFunction = chosen["functions"]!.AsArray()[0]!.AsObject();
        string chooseAddress = chooseFunction["address"]!.GetValue<string>();
        Assert.Equal("choose", chooseFunction["name"]!.GetValue<string>());

        JsonObject detail = OkData("native.function", new JsonObject
        {
            ["binaryId"] = binaryId,
            ["address"] = chooseAddress,
        });
        Assert.Equal("choose", detail["name"]!.GetValue<string>());
        Assert.True(detail["fullySupported"]!.GetValue<bool>());
        Assert.Contains("if (", detail["pseudoC"]!.GetValue<string>());
        Assert.Contains("call", detail["assembly"]!.GetValue<string>());
        Assert.Contains("add", detail["calls"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("mul", detail["calls"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(detail["blocks"]!.AsArray().Count >= 3);
        Assert.NotEmpty(detail["instructions"]!.AsArray());
        Assert.Contains(
            detail["references"]!.AsArray(),
            xref => xref?["kind"]?.GetValue<string>() == "call" &&
                    xref?["targetLabel"]?.GetValue<string>() == "add");

        JsonObject addFunction = OkData("native.functions", new JsonObject
        {
            ["binaryId"] = binaryId,
            ["filter"] = "add",
            ["offset"] = 0,
            ["limit"] = 50,
        });
        string addAddress = addFunction["functions"]!.AsArray()
            .First(f => f?["name"]?.GetValue<string>() == "add")!["address"]!.GetValue<string>();
        JsonObject addDetail = OkData("native.function", new JsonObject
        {
            ["binaryId"] = binaryId,
            ["address"] = addAddress,
        });
        Assert.Contains("return", addDetail["pseudoC"]!.GetValue<string>());
        Assert.Contains(
            addDetail["callers"]!.AsArray(),
            caller => caller?["fromFunction"]?.GetValue<string>() == "choose");

        JsonObject strings = OkData("native.strings", new JsonObject
        {
            ["binaryId"] = binaryId,
            ["filter"] = "GameBench",
            ["offset"] = 0,
            ["limit"] = 20,
        });
        Assert.True(strings["total"]!.GetValue<int>() >= 1);
        Assert.Contains(
            strings["strings"]!.AsArray(),
            node => node?["value"]?.GetValue<string>() == "GameBench native fixture");

        JsonObject closed = OkData("native.close", new JsonObject { ["binaryId"] = binaryId });
        Assert.True(closed["closed"]!.GetValue<bool>());
        ErrorResponse("native.functions", new JsonObject { ["binaryId"] = binaryId }, "Unknown native binary");
    }

    [Fact]
    public void NativeLoad_InvalidFilesAndAddresses_ReturnErrors()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-native-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ErrorResponse("native.load", new JsonObject { ["path"] = Path.Combine(dir, "missing.elf") }, "not found");
            string text = Path.Combine(dir, "text.elf");
            File.WriteAllText(text, "not an ELF file");
            ErrorResponse("native.load", new JsonObject { ["path"] = text }, "Could not open native ELF");
            ErrorResponse("native.load", new JsonObject { ["path"] = dir }, "directory");

            JsonObject loaded = OkData("native.load", new JsonObject { ["path"] = NativeFixtureCompiler.Path });
            string binaryId = loaded["binaryId"]!.GetValue<string>();
            ErrorResponse("native.function", new JsonObject
            {
                ["binaryId"] = binaryId,
                ["address"] = "0x1",
            }, "No executable function");
            ErrorResponse("native.function", new JsonObject
            {
                ["binaryId"] = binaryId,
                ["address"] = "nonsense",
            }, "Invalid address");
            ErrorResponse("native.functions", new JsonObject { ["binaryId"] = "nat-missing" }, "Unknown native binary");
            OkData("native.close", new JsonObject { ["binaryId"] = binaryId });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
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
        string responseText = BridgeRuntime.ProcessRequest(request.ToJsonString());
        return JsonNode.Parse(responseText)!.AsObject();
    }
}
