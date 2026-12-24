using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TauriCSharpBridge;
using Xunit;

namespace GameBench.Backend.Tests;

public class PatchHandlerTests
{
    [Fact]
    public void CompileApplyVerifyRevert_RoundTripWithBackupAndJournal()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());

        string workDir = Path.Combine(Path.GetTempPath(), "gamebench-patch-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string targetPath = Path.Combine(workDir, "GameBench.DecompilerFixture.dll");
        File.Copy(FindFixtureAssembly(), targetPath);
        try
        {
            byte[] originalBytes = File.ReadAllBytes(targetPath);
            string originalSha = Sha256(originalBytes);

            JsonObject loaded = OkData("decompiler.load", new JsonObject { ["path"] = targetPath });
            string assemblyId = loaded["assemblyId"]!.GetValue<string>();
            string playerToken = FindTypeToken(assemblyId, "GameBench.DecompilerFixture.Player");
            JsonObject type = OkData("decompiler.type", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["typeToken"] = playerToken,
            });
            JsonNode addNode = type["methods"]!.AsArray()
                .First(m => m?["name"]?.GetValue<string>() == "Add")!;
            string addToken = addNode["token"]!.GetValue<string>();

            JsonObject decompiled = OkData("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
            });
            Assert.Equal(playerToken, decompiled["typeToken"]!.GetValue<string>());
            Assert.Equal("GameBench.DecompilerFixture.Player", decompiled["declaringType"]!.GetValue<string>());
            Assert.Equal("int", decompiled["returnType"]!.GetValue<string>());
            Assert.False(decompiled["isStatic"]!.GetValue<bool>());
            Assert.False(decompiled["isConstructor"]!.GetValue<bool>());
            string template = decompiled["editTemplate"]!.GetValue<string>();
            Assert.Contains("public int Add(int a, int b)", template);
            Assert.Contains("return", template);
            Assert.Contains("+", template);

            // One-click recipe shape: synthesize a bool method body from its edit header.
            JsonNode aliveNode = type["methods"]!.AsArray()
                .First(m => m?["name"]?.GetValue<string>() == "IsAlive")!;
            JsonObject aliveDecompiled = OkData("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = aliveNode["token"]!.GetValue<string>(),
            });
            Assert.Equal("bool", aliveDecompiled["returnType"]!.GetValue<string>());
            string aliveTemplate = aliveDecompiled["editTemplate"]!.GetValue<string>();
            string aliveHeader = aliveTemplate[..aliveTemplate.IndexOf('{')].Trim();
            JsonObject recipePreview = OkData("decompiler.previewCompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = aliveNode["token"]!.GetValue<string>(),
                ["source"] = $"{aliveHeader}\n{{\n    return true;\n}}",
            });
            Assert.True(recipePreview["success"]!.GetValue<bool>());

            // Preview diagnostics map compiler line numbers back to the user's snippet lines.
            JsonObject badPreview = OkData("decompiler.previewCompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = "public int Add(int a, int b)\n{\n    return a + ;\n}",
            });
            Assert.False(badPreview["success"]!.GetValue<bool>());
            JsonArray badDiagnostics = badPreview["diagnostics"]!.AsArray();
            Assert.NotEmpty(badDiagnostics);
            Assert.Contains(
                badDiagnostics,
                d => d?["severity"]?.GetValue<string>() == "Error" &&
                     d?["line"]?.GetValue<int>() == 3);

            JsonObject wrongSignature = OkData("decompiler.previewCompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = "public int NotAdd(int a, int b) { return a + b; }",
            });
            Assert.False(wrongSignature["success"]!.GetValue<bool>());
            Assert.True(
                wrongSignature["diagnostics"]!.AsArray().Any(d => d?["id"]?.GetValue<string>() == "GBPATCH001"),
                wrongSignature.ToJsonString());

            const string multiplySource = "public int Add(int a, int b)\n{\n    return a * b;\n}";
            JsonObject goodPreview = OkData("decompiler.previewCompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = multiplySource,
            });
            Assert.True(goodPreview["success"]!.GetValue<bool>());

            JsonObject applied = OkData("decompiler.applyPatch", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = multiplySource,
                ["note"] = "change add to multiply",
            });
            Assert.True(applied["success"]!.GetValue<bool>());
            Assert.True(applied["reloaded"]!.GetValue<bool>());
            Assert.True(applied["restartRequired"]!.GetValue<bool>());
            JsonObject patch1 = applied["patch"]!.AsObject();
            string patch1Id = patch1["id"]!.GetValue<string>();
            Assert.True(patch1["active"]!.GetValue<bool>());
            Assert.Equal("change add to multiply", patch1["note"]!.GetValue<string>());
            string backupPath = patch1["backupPath"]!.GetValue<string>();
            Assert.True(File.Exists(backupPath));
            Assert.Equal(originalBytes, File.ReadAllBytes(backupPath));

            byte[] afterPatch1 = File.ReadAllBytes(targetPath);
            Assert.NotEqual(originalSha, Sha256(afterPatch1));

            // Reopened view of the patched assembly shows the new body.
            JsonObject decompiledAfter = OkData("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
            });
            Assert.Contains("*", decompiledAfter["source"]!.GetValue<string>());
            Assert.DoesNotContain(" + ", decompiledAfter["source"]!.GetValue<string>());

            // Execute the patched method in a collectible load context.
            int invoked = InvokeAdd(targetPath, 6, 7);
            Assert.Equal(42, invoked);

            JsonObject listed = OkData("decompiler.patches", new JsonObject { ["assemblyId"] = assemblyId });
            JsonArray patches = listed["patches"]!.AsArray();
            Assert.Single(patches);
            Assert.Equal(patch1Id, patches[0]!["id"]!.GetValue<string>());
            Assert.True(patches[0]!["active"]!.GetValue<bool>());

            // Second patch stacked on top of the first.
            const string subtractSource = "public int Add(int a, int b)\n{\n    return a - b;\n}";
            JsonObject applied2 = OkData("decompiler.applyPatch", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = subtractSource,
            });
            Assert.True(applied2["success"]!.GetValue<bool>());
            string patch2Id = applied2["patch"]!.AsObject()["id"]!.GetValue<string>();
            byte[] afterPatch2 = File.ReadAllBytes(targetPath);
            Assert.NotEqual(Sha256(afterPatch1), Sha256(afterPatch2));
            JsonObject decompiledAfter2 = OkData("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
            });
            Assert.Contains("-", decompiledAfter2["source"]!.GetValue<string>());
            Assert.False(decompiledAfter2["source"]!.GetValue<string>().Contains('*'));
            Assert.Equal(-1, InvokeAdd(targetPath, 6, 7));

            // Reverting the older patch while a newer one is applied is refused.
            ErrorResponse("decompiler.revertPatch", new JsonObject { ["patchId"] = patch1Id },
                "modified after this patch");

            JsonObject reverted2 = OkData("decompiler.revertPatch", new JsonObject { ["patchId"] = patch2Id });
            Assert.True(reverted2["reverted"]!.GetValue<bool>());
            Assert.Equal(Sha256(afterPatch1), Sha256(File.ReadAllBytes(targetPath)));
            Assert.Contains(assemblyId, reverted2["reloadedAssemblyIds"]!.AsArray()
                .Select(n => n!.GetValue<string>()));

            JsonObject reverted1 = OkData("decompiler.revertPatch", new JsonObject { ["patchId"] = patch1Id });
            Assert.True(reverted1["reverted"]!.GetValue<bool>());
            Assert.Equal(originalBytes, File.ReadAllBytes(targetPath));
            Assert.Equal(originalSha, Sha256(File.ReadAllBytes(targetPath)));

            JsonObject finalSource = OkData("decompiler.decompile", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
            });
            Assert.Contains("+", finalSource["source"]!.GetValue<string>());
            Assert.Equal(13, InvokeAdd(targetPath, 6, 7));

            JsonObject listedFinal = OkData("decompiler.patches", new JsonObject { ["assemblyId"] = assemblyId });
            Assert.All(
                listedFinal["patches"]!.AsArray(),
                node => Assert.False(node!["active"]!.GetValue<bool>()));

            ErrorResponse("decompiler.revertPatch", new JsonObject { ["patchId"] = patch1Id },
                "already reverted");

            OkData("decompiler.close", new JsonObject { ["assemblyId"] = assemblyId });
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    [Fact]
    public void ApplyPatch_InvalidSource_LeavesFileUntouched()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());

        string workDir = Path.Combine(Path.GetTempPath(), "gamebench-patch-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string targetPath = Path.Combine(workDir, "GameBench.DecompilerFixture.dll");
        File.Copy(FindFixtureAssembly(), targetPath);
        try
        {
            byte[] before = File.ReadAllBytes(targetPath);
            JsonObject loaded = OkData("decompiler.load", new JsonObject { ["path"] = targetPath });
            string assemblyId = loaded["assemblyId"]!.GetValue<string>();
            string playerToken = FindTypeToken(assemblyId, "GameBench.DecompilerFixture.Player");
            JsonObject type = OkData("decompiler.type", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["typeToken"] = playerToken,
            });
            JsonNode addNode = type["methods"]!.AsArray()
                .First(m => m?["name"]?.GetValue<string>() == "Add")!;
            string addToken = addNode["token"]!.GetValue<string>();

            JsonObject result = OkData("decompiler.applyPatch", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = "public int Add(int a, int b) { return nope; }",
            });
            Assert.False(result["success"]!.GetValue<bool>());
            Assert.Contains(
                result["diagnostics"]!.AsArray(),
                d => d?["severity"]?.GetValue<string>() == "Error" &&
                     d?["id"]?.GetValue<string>() == "CS0103");
            Assert.Equal(before, File.ReadAllBytes(targetPath));

            JsonObject deletions = OkData("decompiler.patches", new JsonObject { ["assemblyId"] = assemblyId });
            Assert.Empty(deletions["patches"]!.AsArray());

            // Importing a method from another assembly is remapped/imported by Cecil.
            const string mathSource = "public int Add(int a, int b)\n{\n    return System.Math.Abs(a) + System.Math.Abs(b);\n}";
            JsonObject applied = OkData("decompiler.applyPatch", new JsonObject
            {
                ["assemblyId"] = assemblyId,
                ["methodToken"] = addToken,
                ["source"] = mathSource,
            });
            Assert.True(applied["success"]!.GetValue<bool>(), applied.ToJsonString());
            Assert.Equal(13, InvokeAdd(targetPath, 6, 7));
            string patchId = applied["patch"]!.AsObject()["id"]!.GetValue<string>();
            OkData("decompiler.revertPatch", new JsonObject { ["patchId"] = patchId });
            Assert.Equal(before, File.ReadAllBytes(targetPath));

            OkData("decompiler.close", new JsonObject { ["assemblyId"] = assemblyId });
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    [Fact]
    public void PatchJournal_SkipsCorruptLines()
    {
        using var dataDir = new TempDataDir();
        BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
        string patchesDir = Path.Combine(dataDir.StoragePath, "patches");
        Directory.CreateDirectory(patchesDir);
        File.WriteAllText(
            Path.Combine(patchesDir, "journal.jsonl"),
            "not-json\n" +
            "{\"kind\":\"apply\",\"id\":\"abc123\",\"assemblyPath\":\"/tmp/none.dll\",\"typeName\":\"T\",\"methodToken\":\"0x06000001\",\"methodSignature\":\"void M()\",\"backupPath\":\"/tmp/b\",\"originalSha256\":\"aa\",\"patchedSha256\":\"bb\",\"note\":\"n\",\"appliedAtUtc\":\"2026-01-01T00:00:00Z\"}\n");

        JsonObject listed = OkData("decompiler.patches");
        JsonArray patches = listed["patches"]!.AsArray();
        Assert.Single(patches);
        Assert.Equal("abc123", patches[0]!["id"]!.GetValue<string>());
        Assert.True(patches[0]!["active"]!.GetValue<bool>());
    }

    private static string FindTypeToken(string assemblyId, string fullName)
    {
        JsonObject types = OkData("decompiler.types", new JsonObject
        {
            ["assemblyId"] = assemblyId,
            ["filter"] = fullName,
            ["offset"] = 0,
            ["limit"] = 50,
        });
        JsonNode? match = types["types"]!.AsArray()
            .FirstOrDefault(t => t?["fullName"]?.GetValue<string>() == fullName);
        Assert.NotNull(match);
        return match!["token"]!.GetValue<string>();
    }

    private static int InvokeAdd(string assemblyPath, int a, int b)
    {
        // Load a unique copy so repeated verifications never observe a cached assembly image.
        string copyPath = Path.Combine(
            Path.GetTempPath(),
            "gamebench-patch-run-" + Guid.NewGuid().ToString("N") + ".dll");
        File.Copy(assemblyPath, copyPath);
        var context = new AssemblyLoadContext("gb-test-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromAssemblyPath(copyPath);
            Type player = assembly.GetType("GameBench.DecompilerFixture.Player")
                ?? throw new InvalidOperationException("Player type missing from patched assembly.");
            object instance = Activator.CreateInstance(player)
                ?? throw new InvalidOperationException("Could not create Player instance.");
            MethodInfo add = player.GetMethod("Add", [typeof(int), typeof(int)])
                ?? throw new InvalidOperationException("Add method missing from patched assembly.");
            return (int)add.Invoke(instance, [a, b])!;
        }
        finally
        {
            context.Unload();
            try
            {
                File.Delete(copyPath);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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
                string candidate = Path.Combine(
                    cursor.FullName,
                    "tests",
                    "GameBench.DecompilerFixture",
                    "bin",
                    config,
                    "net11.0",
                    "GameBench.DecompilerFixture.dll");
                if (File.Exists(candidate))
                    return candidate;
            }
            cursor = cursor.Parent;
        }

        throw new FileNotFoundException("GameBench.DecompilerFixture.dll was not found. Build the solution first.");
    }

    private sealed class TempDataDir : IDisposable
    {
        private readonly string? _previous;

        public string StoragePath { get; }

        public TempDataDir()
        {
            _previous = Environment.GetEnvironmentVariable("GAMEBENCH_DATA_DIR");
            StoragePath = Path.Combine(
                Path.GetTempPath(),
                "gamebench-patch-data-" + Guid.NewGuid().ToString("N"));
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
}
