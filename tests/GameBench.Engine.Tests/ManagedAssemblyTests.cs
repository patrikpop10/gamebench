using GameBench.Engine;
using Xunit;

namespace GameBench.Engine.Tests;

public class ManagedAssemblyTests
{
    [Fact]
    public void IlDecoder_DecodesInstructionsAndOperands()
    {
        byte[] il =
        [
            0x20, 0x78, 0x56, 0x34, 0x12, // ldc.i4 0x12345678
            0x0B,                         // stloc.1
            0x2A,                         // ret
            0xFE, 0x01,                   // ceq
        ];

        List<IlInstruction> instructions = IlDecoder.Decode(il);

        Assert.Equal(4, instructions.Count);
        Assert.Equal(0, instructions[0].Offset);
        Assert.Equal(5, instructions[0].Size);
        Assert.Equal("ldc.i4", instructions[0].OpCode);
        Assert.Equal(0x12345678, instructions[0].IntValue);
        Assert.Equal("305419896", instructions[0].Operand);

        Assert.Equal("stloc.1", instructions[1].OpCode);
        Assert.Equal(5, instructions[1].Offset);
        Assert.Equal(1, ManagedAssembly.ExtractVariableIndex(instructions[1]));

        Assert.Equal("ret", instructions[2].OpCode);
        Assert.Equal(6, instructions[2].Offset);

        Assert.Equal("ceq", instructions[3].OpCode);
        Assert.Equal(7, instructions[3].Offset);
        Assert.Equal(2, instructions[3].Size);
    }

    [Fact]
    public void Assembly_EnumeratesTypesMethodsFieldsAndSearch()
    {
        using ManagedAssembly assembly = ManagedAssembly.Open(FindFixtureAssembly());
        Assert.Equal("GameBench.DecompilerFixture", assembly.Info.Name);
        Assert.Equal("1.0.0.0", assembly.Info.Version);
        Assert.True(assembly.Info.TypeCount >= 2);

        ManagedTypePage page = assembly.GetTypes("Player", 0, 50);
        Assert.True(page.Total >= 1);
        ManagedTypeSummary? player = page.Types.FirstOrDefault(t => t.FullName == "GameBench.DecompilerFixture.Player");
        Assert.NotNull(player);
        Assert.Equal("class", player!.Kind);
        Assert.True(player.MethodCount > 5);
        Assert.True(player.FieldCount >= 3);

        ManagedTypeDetail detail = assembly.GetTypeDetail(player.Token);
        Assert.Equal("GameBench.DecompilerFixture.Player", detail.FullName);
        Assert.Contains(detail.Fields, f => f.Name == "Health" && f.TypeName == "int");
        Assert.Contains(detail.Fields, f => f.Name == "s_value" && f.IsStatic);

        ManagedMethodInfo? add = detail.Methods.FirstOrDefault(m => m.Name == "Add");
        Assert.NotNull(add);
        Assert.Equal("int", add!.ReturnType);
        Assert.Equal(new[] { "a", "b" }, add.ParameterNames);
        Assert.Equal(new[] { "int", "int" }, add.ParameterTypes);

        ManagedSearchResult search = assembly.Search("Factorial", 50);
        Assert.Contains(search.Methods, m => m.Name == "Factorial" && m.TypeFullName.EndsWith("Player"));
        ManagedSearchResult typeSearch = assembly.Search("MathHelpers", 50);
        Assert.Contains(typeSearch.Types, t => t.FullName.EndsWith("MathHelpers"));
    }

    [Fact]
    public void Decompile_StraightLineMethods()
    {
        using ManagedAssembly assembly = ManagedAssembly.Open(FindFixtureAssembly());
        ManagedTypeSummary player = assembly.GetTypes("Player", 0, 50).Types
            .First(t => t.FullName.EndsWith("Player"));
        ManagedTypeDetail detail = assembly.GetTypeDetail(player.Token);
        Dictionary<string, int> tokens = detail.Methods.ToDictionary(m => m.Name, m => m.Token);

        DecompiledMethod getHealth = assembly.DecompileMethod(tokens["GetHealth"]);
        Assert.Contains("return", getHealth.Source);
        Assert.Contains("Health", getHealth.Source);
        Assert.True(getHealth.FullySupported);

        DecompiledMethod add = assembly.DecompileMethod(tokens["Add"]);
        Assert.Contains("a", add.Source);
        Assert.Contains("b", add.Source);
        Assert.Contains("+", add.Source);
        Assert.True(add.FullySupported);
        Assert.NotEmpty(add.Instructions);

        DecompiledMethod compute = assembly.DecompileMethod(tokens["Compute"]);
        Assert.Contains("*", compute.Source);
        Assert.Contains("+", compute.Source);
        Assert.Contains("1", compute.Source);

        DecompiledMethod alive = assembly.DecompileMethod(tokens["IsAlive"]);
        Assert.Contains("Health", alive.Source);
        Assert.Contains(">", alive.Source);

        DecompiledMethod getName = assembly.DecompileMethod(tokens["GetName"]);
        Assert.Contains("return", getName.Source);
        Assert.Contains("Name", getName.Source);
        Assert.True(getName.FullySupported);

        DecompiledMethod describe = assembly.DecompileMethod(tokens["Describe"]);
        Assert.Contains("Health", describe.Source);
        Assert.NotEmpty(describe.Instructions);

        DecompiledMethod damage = assembly.DecompileMethod(tokens["Damage"]);
        Assert.Contains("Max", damage.Source);
        Assert.Contains("Health", damage.Source);

        DecompiledMethod readStatic = assembly.DecompileMethod(tokens["ReadStatic"]);
        Assert.Contains("s_value", readStatic.Source);
    }

    [Fact]
    public void Decompile_BranchingAndLoopMethods_WithLabels()
    {
        using ManagedAssembly assembly = ManagedAssembly.Open(FindFixtureAssembly());
        ManagedTypeSummary player = assembly.GetTypes("Player", 0, 50).Types
            .First(t => t.FullName.EndsWith("Player"));
        ManagedTypeDetail detail = assembly.GetTypeDetail(player.Token);
        Dictionary<string, int> tokens = detail.Methods.ToDictionary(m => m.Name, m => m.Token);

        DecompiledMethod pick = assembly.DecompileMethod(tokens["Pick"]);
        Assert.Contains("return", pick.Source);
        Assert.Contains("goto IL_", pick.Source);
        Assert.Contains("\"yes\"", pick.Source);
        Assert.Contains("\"no\"", pick.Source);
        Assert.True(pick.Instructions.Count > 5);

        DecompiledMethod factorial = assembly.DecompileMethod(tokens["Factorial"]);
        Assert.Contains("goto IL_", factorial.Source);
        Assert.Contains("return", factorial.Source);
        Assert.Contains("*", factorial.Source);
        Assert.Contains(factorial.Instructions, i => i.OpCode is "brtrue.s" or "cgt" or "ceq" ||
                                                     i.OpCode.StartsWith("blt", StringComparison.Ordinal) ||
                                                     i.OpCode.StartsWith("ble", StringComparison.Ordinal));
    }

    [Fact]
    public void FindXrefs_ReturnsCallersInAssembly()
    {
        using ManagedAssembly assembly = ManagedAssembly.Open(FindFixtureAssembly());
        ManagedTypeSummary player = assembly.GetTypes("Player", 0, 50).Types
            .First(t => t.FullName.EndsWith("Player"));
        ManagedTypeDetail detail = assembly.GetTypeDetail(player.Token);
        ManagedMethodInfo pick = detail.Methods.First(m => m.Name == "Pick");

        IReadOnlyList<MethodXref> xrefs = assembly.FindXrefs(pick.Token);

        Assert.Contains(
            xrefs,
            x => x.CallerMethod == "Caller" &&
                 x.CallerType.EndsWith("Player") &&
                 x.OpCode is "call" or "callvirt");
    }

    [Fact]
    public void MalformedInputs_AreRejectedWithoutCrashing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-managed-fuzz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string empty = Path.Combine(dir, "empty.dll");
            File.WriteAllBytes(empty, []);
            Assert.ThrowsAny<Exception>(() => ManagedAssembly.Open(empty));

            string text = Path.Combine(dir, "text.dll");
            File.WriteAllText(text, "this is not a PE file at all");
            Assert.ThrowsAny<Exception>(() => ManagedAssembly.Open(text));

            string missing = Path.Combine(dir, "missing.dll");
            Assert.ThrowsAny<Exception>(() => ManagedAssembly.Open(missing));

            string fixture = FindFixtureAssembly();
            byte[] truncatedBytes = File.ReadAllBytes(fixture)[..Math.Min(128, (int)new FileInfo(fixture).Length)];
            string truncated = Path.Combine(dir, "truncated.dll");
            File.WriteAllBytes(truncated, truncatedBytes);
            Assert.ThrowsAny<Exception>(() => ManagedAssembly.Open(truncated));

            var random = new Random(1234);
            for (int i = 0; i < 12; i++)
            {
                byte[] blob = new byte[random.Next(1, 2048)];
                random.NextBytes(blob);
                string path = Path.Combine(dir, $"fuzz-{i}.dll");
                File.WriteAllBytes(path, blob);
                Assert.ThrowsAny<Exception>(() => ManagedAssembly.Open(path));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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
