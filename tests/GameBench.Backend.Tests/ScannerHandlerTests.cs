using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace GameBench.Backend.Tests;

public class ScannerHandlerTests
{
    private const long U32Offset = 0x100;
    private const uint InitialU32 = 0x13579BDF;

    [Fact]
    public void ProcessAttachScanRefinePageRelease_RoundTrip()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();

        JsonObject processes = OkData("scanner.processes");
        JsonArray processArray = processes["processes"]!.AsArray();
        Assert.Contains(processArray, node => node?["pid"]?.GetValue<int>() == fixture.Pid);
        Assert.Contains(
            processArray,
            node =>
                node?["pid"]?.GetValue<int>() == fixture.Pid &&
                node?["cmdline"]?.GetValue<string>().Contains("GameBench.ScanFixture", StringComparison.Ordinal) == true);

        JsonObject attached = OkData("scanner.attach", new JsonObject { ["pid"] = fixture.Pid });
        Assert.Equal(fixture.Pid, attached["pid"]!.GetValue<int>());
        Assert.True(attached["readableRegions"]!.GetValue<int>() > 0);
        Assert.True(attached["readableBytes"]!.GetValue<long>() > 0);
        Assert.True(attached["canReadMemory"]!.GetValue<bool>());

        long targetAddress = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{targetAddress:X}";

        JsonObject scan = OkData("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = unchecked((uint)InitialU32).ToString(CultureInfo.InvariantCulture),
            ["maxResults"] = 1000,
            ["operationId"] = "op-scan",
        });

        string sessionId = scan["sessionId"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(sessionId));
        Assert.Equal("op-scan", scan["operationId"]!.GetValue<string>());
        Assert.True(scan["hitCount"]!.GetValue<int>() >= 1);
        Assert.False(scan["truncated"]!.GetValue<bool>());
        Assert.Contains(
            scan["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex);

        // Change the target value and refine with "Increased".
        const uint increased = InitialU32 + 1;
        ProcessSession.Open(fixture.Pid).WriteMemory(targetAddress, BitConverter.GetBytes(increased));

        JsonObject refined = OkData("scanner.refine", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["compare"] = "Increased",
            ["operationId"] = "op-refine",
        });

        Assert.Equal(sessionId, refined["sessionId"]!.GetValue<string>());
        Assert.Equal("op-refine", refined["operationId"]!.GetValue<string>());
        JsonNode? targetHit = refined["hits"]!.AsArray()
            .FirstOrDefault(hit => hit?["address"]?.GetValue<string>() == targetHex);
        Assert.NotNull(targetHit);
        Assert.Equal(
            increased.ToString(CultureInfo.InvariantCulture),
            targetHit!["value"]!.GetValue<string>());

        JsonObject page = OkData("scanner.page", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["offset"] = 0,
            ["limit"] = 1,
        });
        Assert.Single(page["hits"]!.AsArray());
        Assert.Equal(refined["hitCount"]!.GetValue<int>(), page["total"]!.GetValue<int>());

        JsonObject released = OkData("scanner.release", new JsonObject { ["sessionId"] = sessionId });
        Assert.True(released["released"]!.GetValue<bool>());

        ErrorResponse("scanner.refine", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["compare"] = "Changed",
        }, "Unknown scan session");
    }

    [Fact]
    public void Scan_InvalidInputs_ReturnErrorResponses()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();

        ErrorResponse("scanner.attach", new JsonObject { ["pid"] = 999_999_999 }, "does not exist");

        ErrorResponse("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = "not-a-number",
        }, "not a valid");

        ErrorResponse("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "NoSuchType",
            ["value"] = "1",
        }, "Invalid valueType");

        ErrorResponse("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
        }, "Missing or invalid string parameter 'value'");
    }

    [Fact]
    public void Cancel_UnknownOperation_And_MaxResults_Truncation()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();

        JsonObject cancel = OkData("scanner.cancel", new JsonObject { ["operationId"] = "does-not-exist" });
        Assert.False(cancel["cancelled"]!.GetValue<bool>());

        JsonObject scan = OkData("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U8",
            ["value"] = "0",
            ["maxResults"] = 5,
        });

        Assert.Equal(5, scan["hitCount"]!.GetValue<int>());
        Assert.True(scan["truncated"]!.GetValue<bool>());
        Assert.Equal(5, scan["hits"]!.AsArray().Count);

        string sessionId = scan["sessionId"]!.GetValue<string>();
        OkData("scanner.release", new JsonObject { ["sessionId"] = sessionId });
    }

    private static JsonObject OkData(string method, JsonObject? parameters = null)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.True(
            envelope["ok"]?.GetValue<bool>() == true,
            $"Expected ok response for {method}, got: {envelope.ToJsonString()}");
        return envelope["data"] as JsonObject ?? new JsonObject();
    }

    private static void ErrorResponse(string method, JsonObject? parameters, string expectedFragment)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.False(
            envelope["ok"]?.GetValue<bool>() == true,
            $"Expected error response for {method}, got: {envelope.ToJsonString()}");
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

    private sealed class FixtureProcess : IDisposable
    {
        private readonly Process _process;

        public int Pid => _process.Id;
        public long BaseAddress { get; }

        public FixtureProcess()
        {
            string dll = FindFixtureDll();
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(dll);

            _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start GameBench.ScanFixture.");
            string? line = _process.StandardOutput.ReadLine();
            if (line is null)
            {
                string err = _process.StandardError.ReadToEnd();
                _process.Dispose();
                throw new InvalidOperationException($"Fixture produced no output: {err}");
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[0] != "READY")
            {
                _process.Kill(entireProcessTree: true);
                throw new InvalidOperationException($"Unexpected fixture output: {line}");
            }

            BaseAddress = Convert.ToInt64(parts[2], 16);
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.StandardInput.Close();
                    if (!_process.WaitForExit(1500))
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(1500);
                    }
                }
            }
            catch
            {
                // best-effort cleanup
            }
            finally
            {
                _process.Dispose();
            }
        }

        private static string FindFixtureDll()
        {
            string baseDir = AppContext.BaseDirectory;
            string config = baseDir.Contains(
                $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal)
                ? "Release"
                : "Debug";

            DirectoryInfo? cursor = new(baseDir);
            while (cursor is not null)
            {
                if (File.Exists(Path.Combine(cursor.FullName, "GameBench.slnx")))
                {
                    string binRoot = Path.Combine(cursor.FullName, "tests", "GameBench.ScanFixture", "bin", config);
                    if (Directory.Exists(binRoot))
                    {
                        foreach (string candidateDir in Directory.EnumerateDirectories(binRoot))
                        {
                            string candidate = Path.Combine(candidateDir, "GameBench.ScanFixture.dll");
                            if (File.Exists(candidate))
                                return candidate;
                        }
                    }

                    string direct = Path.Combine(binRoot, "net11.0", "GameBench.ScanFixture.dll");
                    if (File.Exists(direct))
                        return direct;
                }

                cursor = cursor.Parent;
            }

            throw new FileNotFoundException("GameBench.ScanFixture.dll was not found. Build the solution first.");
        }
    }
}
