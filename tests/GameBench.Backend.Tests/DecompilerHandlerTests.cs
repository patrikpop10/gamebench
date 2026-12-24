using System.Text.Json.Nodes;
using GameBench.Engine;
using TauriCSharpBridge;
using Xunit;

namespace GameBench.Backend.Tests;

public class DecompilerHandlerTests
{
    [Fact]
    public void LoadTypesSearchDecompileXrefsClose_RoundTrip()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string fixture = FindFixtureAssembly();

        JsonObject loaded = OkData("decompiler.load", new JsonObject { ["path"] = fixture });
        string assemblyId = loaded["assemblyId"]!.GetValue<string>();
        JsonObject info = loaded["info"]!.AsObject();
        Assert.Equal("GameBench.DecompilerFixture", info["name"]!.GetValue<string>());
        Assert.Equal("1.0.0.0", info["version"]!.GetValue<string>());
        Assert.True(info["typeCount"]!.GetValue<int>() >= 2);
        Assert.True(info["methodCount"]!.GetValue<int>() >= 10);

        JsonObject list = OkData("decompiler.types", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["filter"] = "Player",
            ["offset"] = 0,
            ["limit"] = 50,
        });
        Assert.True(list["total"]!.GetValue<int>() >= 1);
        JsonNode? playerNode = list["types"]!.AsArray()
            .FirstOrDefault(t => t?["fullName"]?.GetValue<string>() == "GameBench.DecompilerFixture.Player");
        Assert.NotNull(playerNode);
        string playerToken = playerNode!["token"]!.GetValue<string>();
        Assert.Equal("class", playerNode["kind"]!.GetValue<string>());

        JsonObject type = OkData("decompiler.type", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["typeToken"] = playerToken,
        });
        Assert.Equal("GameBench.DecompilerFixture.Player", type["fullName"]!.GetValue<string>());
        Assert.Contains(type["fields"]!.AsArray(), f => f?["name"]?.GetValue<string>() == "Health");
        JsonArray methods = type["methods"]!.AsArray();
        JsonNode? addNode = methods.FirstOrDefault(m => m?["name"]?.GetValue<string>() == "Add");
        Assert.NotNull(addNode);
        string addToken = addNode!["token"]!.GetValue<string>();
        Assert.Equal("int Add(int a, int b)", addNode["signature"]!.GetValue<string>());

        JsonObject search = OkData("decompiler.search", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["query"] = "Factorial",
        });
        Assert.Contains(
            search["methods"]!.AsArray(),
            m => m?["name"]?.GetValue<string>() == "Factorial");

        JsonObject decompiled = OkData("decompiler.decompile", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["methodToken"] = addToken,
        });
        Assert.True(decompiled["fullySupported"]!.GetValue<bool>());
        string source = decompiled["source"]!.GetValue<string>();
        Assert.Contains("Add(int a, int b)", source);
        Assert.Contains("a", source);
        Assert.Contains("b", source);
        Assert.Contains("+", source);
        Assert.NotEmpty(decompiled["instructions"]!.AsArray());

        JsonNode? pickNode = methods.FirstOrDefault(m => m?["name"]?.GetValue<string>() == "Pick");
        Assert.NotNull(pickNode);
        JsonObject xrefs = OkData("decompiler.xrefs", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["token"] = pickNode!["token"]!.GetValue<string>(),
        });
        Assert.True(xrefs["count"]!.GetValue<int>() >= 1);
        Assert.Contains(
            xrefs["xrefs"]!.AsArray(),
            x => x?["callerMethod"]?.GetValue<string>() == "Caller" &&
                 x?["callerType"]?.GetValue<string>().EndsWith("Player") == true);

        JsonObject closed = OkData("decompiler.close", new JsonObject { ["assemblyId"] = assemblyId });
        Assert.True(closed["closed"]!.GetValue<bool>());
        ErrorResponse("decompiler.types", new JsonObject { ["assemblyId"] = assemblyId }, "Unknown assembly");
    }

    [Fact]
    public void Load_InvalidFiles_ReturnsErrorResponses()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-decomp-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ErrorResponse("decompiler.load", new JsonObject { ["path"] = Path.Combine(dir, "missing.dll") }, "not found");

            string textPath = Path.Combine(dir, "text.dll");
            File.WriteAllText(textPath, "not a managed assembly");
            ErrorResponse("decompiler.load", new JsonObject { ["path"] = textPath }, "Could not open");

            ErrorResponse("decompiler.load", new JsonObject { ["path"] = dir }, "directory");

            JsonObject loaded = OkData("decompiler.load", new JsonObject { ["path"] = FindFixtureAssembly() });
            string assemblyId = loaded["assemblyId"]!.GetValue<string>();
            ErrorResponse("decompiler.type", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["typeToken"] = "0x02FFFFFF",
            }, "Unknown type");
            ErrorResponse("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = "nonsense",
            }, "Invalid token");
            OkData("decompiler.close", new JsonObject { ["assemblyId"] = assemblyId });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Discover_CurrentProcess_ReturnsExecutableAndCandidates()
    {
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        JsonObject discovery = OkData("decompiler.discover", new JsonObject
        {
            ["pid"] = Environment.ProcessId,
        });

        Assert.Equal(Environment.ProcessId, discovery["pid"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(discovery["displayName"]!.GetValue<string>()));
        string executable = discovery["executable"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(executable));
        Assert.True(File.Exists(executable));
        JsonArray candidates = discovery["candidates"]!.AsArray();
        Assert.NotEmpty(candidates);
        Assert.Contains(
            candidates,
            candidate => candidate?["path"]?.GetValue<string>() == executable &&
                         candidate?["source"]?.GetValue<string>() == "process executable");

        ErrorResponse("decompiler.discover", new JsonObject { ["pid"] = 999_999_999 }, "does not exist");
    }

    [Fact]
    public void CollectCandidates_FindsManagedGameAssembliesAndIl2CppMarkers()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-discover-" + Guid.NewGuid().ToString("N"));
        string monoDir = Path.Combine(dir, "mono-game");
        string managedDir = Path.Combine(monoDir, "Demo_Data", "Managed");
        Directory.CreateDirectory(managedDir);
        string fixture = FindFixtureAssembly();
        string assemblyCSharp = Path.Combine(managedDir, "Assembly-CSharp.dll");
        File.Copy(fixture, assemblyCSharp);
        File.Copy(fixture, Path.Combine(managedDir, "Other.dll"));
        string launcher = Path.Combine(monoDir, "Demo.x86_64");
        File.WriteAllBytes(launcher, [0x7F, 0x45, 0x4C, 0x46]);
        string mappedDll = Path.Combine(monoDir, "mapped.dll");
        File.Copy(fixture, mappedDll);
        try
        {
            var regions = new List<MemoryRegion>
            {
                new(0x1000, 0x2000, "r--p", 0, mappedDll),
                new(0x2000, 0x3000, "r-xp", 0, launcher),
            };
            var (candidates, il2cpp, managedDirectory) =
                BinaryDiscovery.CollectCandidates(launcher, monoDir, regions);

            Assert.False(il2cpp);
            Assert.Equal(managedDir, managedDirectory);
            Assert.Equal(launcher, candidates[0].Path);
            Assert.False(candidates[0].IsManaged);
            DiscoveredBinary firstManaged = candidates.First(c => c.IsManaged);
            Assert.Equal("Assembly-CSharp.dll", firstManaged.Name);
            Assert.Equal("managed folder", firstManaged.Source);
            Assert.Contains(candidates, c => c.Name == "Other.dll" && c.IsManaged);
            Assert.Contains(candidates, c => c.Name == "mapped.dll" && c.IsManaged &&
                                             c.Source == "process mapping");

            string il2cppDir = Path.Combine(dir, "il2cpp-game");
            string dataDir = Path.Combine(il2cppDir, "Demo_Data");
            Directory.CreateDirectory(Path.Combine(dataDir, "il2cpp_data"));
            string il2cppLauncher = Path.Combine(il2cppDir, "Demo.x86_64");
            File.WriteAllBytes(il2cppLauncher, [0x7F, 0x45, 0x4C, 0x46]);
            string gameAssembly = Path.Combine(il2cppDir, "GameAssembly.so");
            File.WriteAllBytes(gameAssembly, [0x7F, 0x45, 0x4C, 0x46]);
            var (il2cppCandidates, il2cppFlag, il2cppManagedDir) =
                BinaryDiscovery.CollectCandidates(il2cppLauncher, il2cppDir, []);

            Assert.True(il2cppFlag);
            Assert.Null(il2cppManagedDir);
            Assert.Contains(il2cppCandidates, c => c.Name == "GameAssembly.so" && !c.IsManaged);
            Assert.DoesNotContain(il2cppCandidates, c => c.IsManaged);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static JsonObject OkData(string method, JsonObject? parameters = null)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.True(
            envelope["ok"]?.GetValue<bool>() == true,
            $"Expected ok for {method}, got: {envelope.ToJsonString()}");
        return envelope["data"] as JsonObject ?? new JsonObject();
    }

    private static void ErrorResponse(string method, JsonObject? parameters, string expectedFragment)
    {
        JsonObject envelope = Invoke(method, parameters);
        Assert.False(
            envelope["ok"]?.GetValue<bool>() == true,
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

    private static string FindFixtureAssembly()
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
                string binRoot = Path.Combine(cursor.FullName, "tests", "GameBench.DecompilerFixture", "bin", config);
                if (Directory.Exists(binRoot))
                {
                    foreach (string candidateDir in Directory.EnumerateDirectories(binRoot))
                    {
                        string candidate = Path.Combine(candidateDir, "GameBench.DecompilerFixture.dll");
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }

                string direct = Path.Combine(binRoot, "net11.0", "GameBench.DecompilerFixture.dll");
                if (File.Exists(direct))
                    return direct;
            }

            cursor = cursor.Parent;
        }

        throw new FileNotFoundException("GameBench.DecompilerFixture.dll was not found. Build the solution first.");
    }
}
