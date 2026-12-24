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
    private const long FloatOffset = 0x400;
    private const long DoubleOffset = 0x408;
    private const long PointerOneOffset = 0x600;
    private const long PointerTwoOffset = 0x610;
    private const uint InitialU32 = 0x13579BDF;

    [Fact]
    public void ProcessAttachScanRefinePageRelease_RoundTrip()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();

        JsonObject processes = OkData("scanner.processes");
        JsonArray processArray = processes["processes"]!.AsArray();
        Assert.Contains(processArray, node => node?["pid"]?.GetValue<int>() == fixture.Pid);
        JsonNode? fixtureNode = processArray.FirstOrDefault(
            node => node?["pid"]?.GetValue<int>() == fixture.Pid);
        Assert.NotNull(fixtureNode);
        Assert.Contains("GameBench.ScanFixture", fixtureNode!["cmdline"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("dotnet", fixtureNode["displayName"]!.GetValue<string>());
        Assert.Equal("process", fixtureNode["kind"]!.GetValue<string>());
        Assert.Contains("dotnet", fixtureNode["executable"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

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

        ErrorResponse("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = "1",
            ["scope"] = "sideways",
        }, "Invalid scope");
    }

    [Fact]
    public void WritableScope_RefreshValues_UndoRefine_Workflow()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        long targetAddress = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{targetAddress:X}";
        string initialText = InitialU32.ToString(CultureInfo.InvariantCulture);

        JsonObject scan = OkData("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = initialText,
            ["maxResults"] = 1000,
            ["scope"] = "WritableOnly",
            ["operationId"] = "op-writable",
        });
        string sessionId = scan["sessionId"]!.GetValue<string>();
        Assert.Equal("WritableOnly", scan["scope"]!.GetValue<string>());
        Assert.Equal(0, scan["historyDepth"]!.GetValue<int>());
        JsonNode? targetHit = scan["hits"]!.AsArray()
            .FirstOrDefault(hit => hit?["address"]?.GetValue<string>() == targetHex);
        Assert.NotNull(targetHit);
        Assert.False(string.IsNullOrEmpty(targetHit!["region"]?.GetValue<string>()));

        const uint increased = InitialU32 + 1;
        string increasedText = increased.ToString(CultureInfo.InvariantCulture);
        ProcessSession.Open(fixture.Pid).WriteMemory(targetAddress, BitConverter.GetBytes(increased));

        JsonObject refined = OkData("scanner.refine", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["compare"] = "Changed",
        });
        Assert.Equal(1, refined["historyDepth"]!.GetValue<int>());
        Assert.Contains(
            refined["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex && hit?["value"]?.GetValue<string>() == increasedText);

        JsonObject undone = OkData("scanner.undoRefine", new JsonObject { ["sessionId"] = sessionId });
        Assert.True(undone["undone"]!.GetValue<bool>());
        Assert.Equal(0, undone["historyDepth"]!.GetValue<int>());
        Assert.Contains(
            undone["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex && hit?["value"]?.GetValue<string>() == initialText);
        ErrorResponse("scanner.undoRefine", new JsonObject { ["sessionId"] = sessionId }, "Nothing to undo");

        // Memory is still increased while the restored baseline is initial -> refresh reports the movement.
        JsonObject refreshed = OkData("scanner.refreshValues", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["operationId"] = "op-refresh",
        });
        Assert.Equal("op-refresh", refreshed["operationId"]!.GetValue<string>());
        Assert.True(refreshed["changedCount"]!.GetValue<int>() >= 1);
        Assert.Equal(0, refreshed["unreadableCount"]!.GetValue<int>());
        Assert.Contains(
            refreshed["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex && hit?["value"]?.GetValue<string>() == increasedText);

        PageData(sessionId, limit: 5);
        OkData("scanner.release", new JsonObject { ["sessionId"] = sessionId });
    }

    private JsonObject PageData(string sessionId, int limit)
    {
        JsonObject page = OkData("scanner.page", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["offset"] = 0,
            ["limit"] = limit,
        });
        Assert.Contains(
            page["hits"]!.AsArray(),
            hit => hit?["region"] is JsonValue region && !string.IsNullOrEmpty(region.GetValue<string>()));
        return page;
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
        Assert.Equal(5, scan["maxResults"]!.GetValue<int>());
        Assert.True(scan["truncated"]!.GetValue<bool>());
        Assert.True(scan["initialTruncated"]!.GetValue<bool>());
        Assert.Equal(5, scan["hits"]!.AsArray().Count);

        string sessionId = scan["sessionId"]!.GetValue<string>();
        OkData("scanner.release", new JsonObject { ["sessionId"] = sessionId });
    }

    [Fact]
    public void RangeScan_ReturnsActualMatchedValues()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        long targetAddress = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{targetAddress:X}";

        JsonObject scan = OkData("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = "324508000..324509000",
            ["maxResults"] = 50000,
            ["scope"] = "WritableOnly",
        });
        JsonNode? hit = scan["hits"]!.AsArray()
            .FirstOrDefault(node => node?["address"]?.GetValue<string>() == targetHex);
        Assert.NotNull(hit);
        Assert.Equal(InitialU32.ToString(CultureInfo.InvariantCulture), hit!["value"]!.GetValue<string>());
        OkData("scanner.release", new JsonObject { ["sessionId"] = scan["sessionId"]!.GetValue<string>() });

        ErrorResponse("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "F32",
            ["value"] = "10..5",
        }, "Range minimum");
    }

    [Fact]
    public void MultiScan_ReturnsCandidateGroupsAndRefreshWorksPerGroup()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        string initialText = InitialU32.ToString(CultureInfo.InvariantCulture);

        JsonObject multi = OkData("scanner.multiScan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["scope"] = "WritableOnly",
            ["maxResults"] = 50000,
            ["operationId"] = "op-smart",
            ["candidates"] = new JsonArray(
                new JsonObject
                {
                    ["label"] = "int initial",
                    ["valueType"] = "U32",
                    ["value"] = initialText,
                },
                new JsonObject
                {
                    ["label"] = "float 123.5 range",
                    ["valueType"] = "F32",
                    ["value"] = "123.49..123.51",
                },
                new JsonObject
                {
                    ["label"] = "double 456.75 range",
                    ["valueType"] = "F64",
                    ["value"] = "456.74..456.76",
                }),
        });

        Assert.Equal("op-smart", multi["operationId"]!.GetValue<string>());
        JsonArray groups = multi["groups"]!.AsArray();
        Assert.Equal(3, groups.Count);
        string[] labels = groups.Select(g => g!["label"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "int initial", "float 123.5 range", "double 456.75 range" }, labels);
        Assert.Equal("U32", groups[0]!["valueType"]!.GetValue<string>());
        Assert.Equal("F32", groups[1]!["valueType"]!.GetValue<string>());
        Assert.Equal("F64", groups[2]!["valueType"]!.GetValue<string>());

        string session0 = groups[0]!["sessionId"]!.GetValue<string>();
        string session1 = groups[1]!["sessionId"]!.GetValue<string>();
        string session2 = groups[2]!["sessionId"]!.GetValue<string>();
        Assert.Equal(3, new[] { session0, session1, session2 }.Distinct().Count());

        string targetHex = $"0x{fixture.BaseAddress + U32Offset:X}";
        Assert.Contains(
            groups[0]!["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex);
        Assert.Contains(
            groups[1]!["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == $"0x{fixture.BaseAddress + FloatOffset:X}");
        Assert.Contains(
            groups[2]!["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == $"0x{fixture.BaseAddress + DoubleOffset:X}");

        const uint increased = InitialU32 + 1;
        ProcessSession.Open(fixture.Pid).WriteMemory(
            fixture.BaseAddress + U32Offset,
            BitConverter.GetBytes(increased));
        JsonObject refreshed = OkData("scanner.refreshValues", new JsonObject
        {
            ["sessionId"] = session0,
        });
        Assert.True(refreshed["changedCount"]!.GetValue<int>() >= 1);
        Assert.Contains(
            refreshed["hits"]!.AsArray(),
            hit => hit?["address"]?.GetValue<string>() == targetHex &&
                   hit?["value"]?.GetValue<string>() == increased.ToString(CultureInfo.InvariantCulture));

        OkData("scanner.release", new JsonObject { ["sessionId"] = session0 });
        OkData("scanner.release", new JsonObject { ["sessionId"] = session1 });
        OkData("scanner.release", new JsonObject { ["sessionId"] = session2 });

        ErrorResponse("scanner.multiScan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["candidates"] = new JsonArray(),
        }, "at least one scan candidate");

        ErrorResponse("scanner.multiScan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["label"] = "bad range",
                ["valueType"] = "F32",
                ["value"] = "10..5",
            }),
        }, "Invalid candidate");
    }

    [Fact]
    public void Watch_AddSetUndoFreezeRemove_Workflow()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        OkData("watch.clear");

        long target = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{target:X}";
        string initialText = InitialU32.ToString(CultureInfo.InvariantCulture);

        JsonObject added = OkData("watch.add", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["address"] = targetHex,
            ["valueType"] = "U32",
            ["notes"] = "health",
        });
        string watchId = added["watch"]!["id"]!.GetValue<string>();
        Assert.Equal(initialText, added["watch"]!["value"]!.GetValue<string>());
        Assert.Equal("health", added["watch"]!["notes"]!.GetValue<string>());

        JsonObject renamed = OkData("watch.setNotes", new JsonObject
        {
            ["id"] = watchId,
            ["notes"] = "  player health  ",
        });
        Assert.Equal("player health", renamed["watch"]!["notes"]!.GetValue<string>());
        Assert.Equal(
            "player health",
            OkData("watch.list")["watches"]!.AsArray()[0]!["notes"]!.GetValue<string>());

        JsonObject edited = OkData("watch.setValue", new JsonObject
        {
            ["id"] = watchId,
            ["value"] = "999",
        });
        Assert.Equal("999", edited["watch"]!["value"]!.GetValue<string>());
        Assert.Equal(1, edited["undoCount"]!.GetValue<int>());
        Assert.Equal(999u, ReadU32(fixture.Pid, target));

        JsonObject undone = OkData("watch.undo", new JsonObject { ["id"] = watchId });
        Assert.True(undone["undone"]!.GetValue<bool>());
        Assert.Equal(initialText, undone["restoredValue"]!.GetValue<string>());
        Assert.Equal(0, undone["undoCount"]!.GetValue<int>());
        Assert.Equal(InitialU32, ReadU32(fixture.Pid, target));

        OkData("watch.setValue", new JsonObject { ["id"] = watchId, ["value"] = "777" });
        JsonObject frozen = OkData("watch.freeze", new JsonObject
        {
            ["id"] = watchId,
            ["enabled"] = true,
            ["value"] = "4242",
        });
        Assert.True(frozen["watch"]!["frozen"]!.GetValue<bool>());
        Assert.Equal("4242", frozen["watch"]!["frozenValue"]!.GetValue<string>());
        Assert.Equal(4242u, ReadU32(fixture.Pid, target));

        // External write while frozen must be restored by the freeze timer.
        ProcessSession.Open(fixture.Pid).WriteMemory(target, BitConverter.GetBytes(1u));
        string? observed = null;
        for (int i = 0; i < 30; i++)
        {
            Thread.Sleep(50);
            JsonObject list = OkData("watch.list");
            observed = list["watches"]!.AsArray()[0]!["value"]!.GetValue<string>();
            if (observed == "4242")
                break;
        }
        Assert.Equal("4242", observed);

        JsonObject unfrozen = OkData("watch.freeze", new JsonObject { ["id"] = watchId, ["enabled"] = false });
        Assert.False(unfrozen["watch"]!["frozen"]!.GetValue<bool>());

        OkData("watch.setValue", new JsonObject { ["id"] = watchId, ["value"] = "5" });
        Thread.Sleep(150);
        JsonObject afterUnfreeze = OkData("watch.list");
        Assert.Equal("5", afterUnfreeze["watches"]!.AsArray()[0]!["value"]!.GetValue<string>());

        JsonObject removed = OkData("watch.remove", new JsonObject { ["id"] = watchId });
        Assert.True(removed["removed"]!.GetValue<bool>());
        Assert.Empty(removed["watches"]!.AsArray());
    }

    [Fact]
    public void Tables_SaveLoadDelete_RoundTrip()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        OkData("watch.clear");

        long target = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{target:X}";
        JsonObject added = OkData("watch.add", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["address"] = targetHex,
            ["valueType"] = "U32",
        });
        string watchId = added["watch"]!["id"]!.GetValue<string>();
        OkData("watch.setValue", new JsonObject { ["id"] = watchId, ["value"] = "333" });

        JsonObject linked = OkData("watch.linkMethod", new JsonObject
        {
            ["id"] = watchId,
            ["assemblyName"] = "GameBench.DecompilerFixture",
            ["assemblyPath"] = "/tmp/game/Managed/Assembly-CSharp.dll",
            ["typeName"] = "GameBench.DecompilerFixture.Player",
            ["typeToken"] = "0x02000002",
            ["methodToken"] = "0x06000004",
            ["signature"] = "int Add(int a, int b)",
        });
        Assert.Equal("0x06000004", linked["watch"]!["linkedMethod"]!["methodToken"]!.GetValue<string>());
        Assert.Equal(
            "/tmp/game/Managed/Assembly-CSharp.dll",
            linked["watch"]!["linkedMethod"]!["assemblyPath"]!.GetValue<string>());

        JsonObject saved = OkData("tables.save", new JsonObject { ["name"] = "My Table!" });
        string tableName = saved["name"]!.GetValue<string>();
        Assert.True(saved["saved"]!.GetValue<bool>());
        Assert.Equal("My Table_", tableName);
        Assert.Contains(saved["tables"]!.AsArray(), node => node?.GetValue<string>() == tableName);
        Assert.True(File.Exists(Path.Combine(dataDir.StoragePath, "tables", tableName + ".json")));

        OkData("watch.clear");
        JsonObject loaded = OkData("tables.load", new JsonObject { ["name"] = tableName });
        Assert.True(loaded["loaded"]!.GetValue<bool>());
        JsonArray watches = loaded["watches"]!.AsArray();
        Assert.Single(watches);
        Assert.Equal(targetHex, watches[0]!["address"]!.GetValue<string>());
        Assert.Equal("333", watches[0]!["value"]!.GetValue<string>());
        Assert.Equal("int Add(int a, int b)", watches[0]!["linkedMethod"]!["signature"]!.GetValue<string>());
        Assert.Equal("GameBench.DecompilerFixture.Player", watches[0]!["linkedMethod"]!["typeName"]!.GetValue<string>());

        JsonObject unlinked = OkData("watch.unlinkMethod", new JsonObject { ["id"] = watches[0]!["id"]!.GetValue<string>() });
        Assert.Null(unlinked["watch"]!["linkedMethod"]);

        JsonObject listed = OkData("tables.list");
        Assert.Single(listed["tables"]!.AsArray());
        Assert.Equal(tableName, listed["tables"]!.AsArray()[0]!.GetValue<string>());

        JsonObject deleted = OkData("tables.delete", new JsonObject { ["name"] = tableName });
        Assert.True(deleted["deleted"]!.GetValue<bool>());
        Assert.Empty(deleted["tables"]!.AsArray());
        OkData("watch.clear");
    }

    [Fact]
    public void Snapshots_SaveListDiffDelete_Workflow()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();

        long target = fixture.BaseAddress + U32Offset;
        string targetHex = $"0x{target:X}";
        string initialText = InitialU32.ToString(CultureInfo.InvariantCulture);
        const uint changedValue = InitialU32 + 7;
        string changedText = changedValue.ToString(CultureInfo.InvariantCulture);

        JsonObject scan = OkData("scanner.scan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["valueType"] = "U32",
            ["value"] = initialText,
            ["maxResults"] = 1000,
        });
        string sessionId = scan["sessionId"]!.GetValue<string>();

        JsonObject savedBefore = OkData("scanner.snapshot.save", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["label"] = "before",
        });
        string snapBefore = savedBefore["snapshot"]!["id"]!.GetValue<string>();
        Assert.True(savedBefore["saved"]!.GetValue<bool>());
        Assert.Equal("before", savedBefore["snapshot"]!["label"]!.GetValue<string>());

        ProcessSession.Open(fixture.Pid).WriteMemory(target, BitConverter.GetBytes(changedValue));

        JsonObject savedAfter = OkData("scanner.snapshot.save", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["label"] = "after",
        });
        string snapAfter = savedAfter["snapshot"]!["id"]!.GetValue<string>();

        JsonObject listed = OkData("scanner.snapshot.list");
        Assert.Contains(listed["snapshots"]!.AsArray(), node => node?["id"]?.GetValue<string>() == snapBefore);
        Assert.Contains(listed["snapshots"]!.AsArray(), node => node?["id"]?.GetValue<string>() == snapAfter);

        JsonObject diff = OkData("scanner.snapshot.diff", new JsonObject
        {
            ["a"] = snapBefore,
            ["b"] = snapAfter,
        });
        Assert.True(diff["changedCount"]!.GetValue<int>() >= 1);
        Assert.Contains(
            diff["changed"]!.AsArray(),
            node =>
                node?["address"]?.GetValue<string>() == targetHex &&
                node?["oldValue"]?.GetValue<string>() == initialText &&
                node?["newValue"]?.GetValue<string>() == changedText);

        JsonObject deleted = OkData("scanner.snapshot.delete", new JsonObject { ["id"] = snapBefore });
        Assert.True(deleted["deleted"]!.GetValue<bool>());
        JsonObject listedAfter = OkData("scanner.snapshot.list");
        Assert.DoesNotContain(listedAfter["snapshots"]!.AsArray(), node => node?["id"]?.GetValue<string>() == snapBefore);
        OkData("scanner.release", new JsonObject { ["sessionId"] = sessionId });
    }

    [Fact]
    public void PointerScan_FindsFixturePointerChain()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        using var fixture = new FixtureProcess();
        long target = fixture.BaseAddress + U32Offset;

        JsonObject result = OkData("scanner.pointerScan", new JsonObject
        {
            ["pid"] = fixture.Pid,
            ["targetAddress"] = $"0x{target:X}",
            ["maxDepth"] = 2,
            ["maxResults"] = 100,
        });

        Assert.True(result["chainCount"]!.GetValue<int>() >= 2);
        Assert.Equal($"0x{target:X}", result["targetAddress"]!.GetValue<string>());
        string p1 = $"0x{fixture.BaseAddress + PointerOneOffset:X}";
        string p2 = $"0x{fixture.BaseAddress + PointerTwoOffset:X}";
        Assert.Contains(
            result["chains"]!.AsArray(),
            node =>
                node?["depth"]?.GetValue<int>() == 2 &&
                node?["addresses"]?.AsArray().Count >= 2 &&
                node["addresses"]!.AsArray()[0]?.GetValue<string>() == p2 &&
                node["addresses"]!.AsArray()[1]?.GetValue<string>() == p1);
    }

    private static uint ReadU32(int pid, long address)
    {
        var buffer = new byte[4];
        ProcessSession.Open(pid).ReadMemory(address, buffer);
        return BitConverter.ToUInt32(buffer);
    }

    private sealed class TempDataDir : IDisposable
    {
        private readonly string? _previous;

        public string StoragePath { get; }

        public TempDataDir()
        {
            _previous = Environment.GetEnvironmentVariable("GAMEBENCH_DATA_DIR");
            StoragePath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "gamebench-backend-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(StoragePath);
            Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", StoragePath);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("GAMEBENCH_DATA_DIR", _previous);
            try
            {
                Directory.Delete(StoragePath, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }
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
