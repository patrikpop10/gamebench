using GameBench.Engine;
using Xunit;

namespace GameBench.Engine.Tests;

public class NativeBinaryTests
{
    [Fact]
    public void ElfLoader_ReadsSectionsSymbolsImportsStringsAndRelocations()
    {
        using NativeBinary binary = NativeBinary.Open(NativeFixtureBuilder.Path);
        NativeBinaryInfo info = binary.Info;

        Assert.Equal("x86-64", info.Machine);
        Assert.Equal("executable", info.ElfType);
        Assert.NotEqual(0UL, info.EntryPoint);
        Assert.True(info.SectionCount >= 10);
        Assert.True(info.SegmentCount >= 5);
        Assert.True(info.SymbolCount >= 10);
        Assert.True(info.FunctionCount >= 6);
        Assert.True(info.ImportCount >= 1);
        Assert.True(info.RelocationCount >= 1);
        Assert.True(info.StringCount >= 1);

        Assert.Contains(binary.Sections, s => s.Name == ".text");
        Assert.Contains(binary.Symbols, s => s.Name == "add" && s.Type == "func" && s.IsDefined);
        Assert.Contains(binary.Symbols, s => s.Name == "g_counter" && s.Type == "object");
        Assert.Contains(binary.Imports, i => i.Name == "puts" && i.StubAddress != 0);
        Assert.Contains(binary.Relocations, r => r.SymbolName == "puts");
        Assert.Contains(binary.Strings, s => s.Value == "GameBench native fixture");
    }

    [Fact]
    public void X64Decoder_DecodesCommonOpsAndFallsBackGracefully()
    {
        X64Instruction push = X64Decoder.Decode([0x55], 0x1000);
        Assert.Equal("push", push.Mnemonic);
        Assert.Equal(1, push.Length);
        Assert.Equal("rbp", push.Operands[0].Register);

        X64Instruction movFrame = X64Decoder.Decode([0x48, 0x89, 0xE5], 0x1001);
        Assert.Equal("mov", movFrame.Mnemonic);
        Assert.Equal(3, movFrame.Length);
        Assert.Equal("rbp", movFrame.Operands[0].Register);
        Assert.Equal("rsp", movFrame.Operands[1].Register);

        X64Instruction store = X64Decoder.Decode([0x89, 0x7D, 0xFC], 0x1004);
        Assert.Equal("mov", store.Mnemonic);
        Assert.Equal(3, store.Length);
        Assert.Equal(X64OperandKind.Memory, store.Operands[0].Kind);
        Assert.Contains("[rbp - 0x4]", store.Operands[0].Text);
        Assert.Equal("edi", store.Operands[1].Register);

        X64Instruction cmp = X64Decoder.Decode([0x83, 0x7D, 0xFC, 0x0A], 0x1010);
        Assert.Equal("cmp", cmp.Mnemonic);
        Assert.Equal(4, cmp.Length);
        Assert.Equal(10, cmp.Operands[1].Immediate);

        X64Instruction branch = X64Decoder.Decode([0x7E, 0x11], 0x2000);
        Assert.Equal(X64Flow.Branch, branch.Flow);
        Assert.Equal("jle", branch.Mnemonic);
        Assert.Equal(0x2013UL, branch.DirectTarget);

        X64Instruction call = X64Decoder.Decode([0xE8, 0xB9, 0xFF, 0xFF, 0xFF], 0x3000);
        Assert.Equal(X64Flow.Call, call.Flow);
        Assert.Equal(0x2FBEUL, call.DirectTarget);

        X64Instruction rip = X64Decoder.Decode([0x8B, 0x05, 0x50, 0x2E, 0x00, 0x00], 0x4011C2);
        Assert.Equal(6, rip.Length);
        Assert.Equal("mov", rip.Mnemonic);
        Assert.Equal(0x404018UL, rip.RipTarget);

        X64Instruction unsupported = X64Decoder.Decode([0xFC], 0x4000);
        Assert.True(unsupported.IsUnsupported);
        Assert.Equal("db", unsupported.Mnemonic);
        Assert.Equal(1, unsupported.Length);

        // Random bytes must never throw from the decoder.
        var random = new Random(1234);
        var bytes = new byte[15];
        for (int i = 0; i < 200; i++)
        {
            random.NextBytes(bytes);
            X64Instruction decoded = X64Decoder.Decode(bytes, 0x1000 + (ulong)i);
            Assert.True(decoded.Length >= 1);
        }
    }

    [Fact]
    public void NativeBinary_RecoversFunctionsCfgCallsXrefsAndPseudoC()
    {
        using NativeBinary binary = NativeBinary.Open(NativeFixtureBuilder.Path);
        string[] expected = ["add", "mul", "choose", "loop_sum", "read_global", "main"];
        var functions = binary.GetFunctions(null, 0, 500).ToDictionary(f => f.Name, f => f);
        foreach (string name in expected)
            Assert.Contains(name, functions.Keys);

        NativeFunctionDetail add = binary.GetFunction(functions["add"].Address);
        Assert.True(add.FullySupported);
        Assert.Equal(0, add.UnsupportedCount);
        Assert.Single(add.Blocks);
        Assert.Contains("return", add.PseudoC);
        Assert.Contains("+", add.PseudoC);
        Assert.Contains("local_4", add.PseudoC);
        Assert.Contains("mov", add.Assembly);

        NativeFunctionDetail mul = binary.GetFunction(functions["mul"].Address);
        Assert.True(mul.FullySupported);
        Assert.Contains("*", mul.PseudoC);

        NativeFunctionDetail choose = binary.GetFunction(functions["choose"].Address);
        Assert.True(choose.FullySupported);
        Assert.True(choose.Blocks.Count >= 3);
        Assert.Contains("if (", choose.PseudoC);
        Assert.Contains("goto", choose.PseudoC);
        Assert.Contains("add", choose.Calls);
        Assert.Contains("mul", choose.Calls);
        Assert.Contains("add(", choose.PseudoC);
        Assert.Contains("mul(", choose.PseudoC);
        Assert.Contains(choose.References, x => x.Kind == "call" && x.TargetLabel == "add");
        Assert.Contains(choose.References, x => x.Kind == "call" && x.TargetLabel == "mul");

        NativeFunctionDetail loop = binary.GetFunction(functions["loop_sum"].Address);
        Assert.True(loop.FullySupported);
        Assert.True(loop.Blocks.Count >= 3);
        Assert.Contains("goto", loop.PseudoC);
        Assert.Contains("return", loop.PseudoC);
        Assert.Equal(loop.Instructions.Count, loop.Instructions.Select(i => i.Address).Distinct().Count());

        NativeFunctionDetail addWithCallers = binary.GetFunction(functions["add"].Address);
        Assert.Contains(addWithCallers.Callers, x => x.FromFunction == "choose");

        NativeFunctionDetail readGlobal = binary.GetFunction(functions["read_global"].Address);
        Assert.True(readGlobal.FullySupported);
        Assert.Contains(readGlobal.References, x => x.Kind == "data" && x.TargetLabel == "g_counter");
        Assert.Contains("g_counter", readGlobal.PseudoC);

        NativeFunctionDetail main = binary.GetFunction(functions["main"].Address);
        Assert.True(main.FullySupported);
        Assert.Contains("puts@plt", main.Calls);
        Assert.Contains("loop_sum", main.Calls);
        Assert.Contains("choose", main.Calls);
        Assert.Contains(main.References, x => x.Kind == "call" && x.TargetLabel == "puts@plt");

        Assert.NotEmpty(binary.GetFunctions("choose", 0, 50));
        Assert.Empty(binary.GetFunctions("zzz-no-such-function", 0, 50));
        Assert.Contains(binary.GetStrings("GameBench", 0, 50), s => s.Value.Contains("GameBench native fixture"));
    }

    [Fact]
    public void NativeBinary_RejectsMalformedAndWrongArchitecture()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-elf-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string text = Path.Combine(dir, "text.elf");
            File.WriteAllText(text, "not an elf file");
            Assert.Throws<InvalidDataException>(() => NativeBinary.Open(text));

            string truncated = Path.Combine(dir, "truncated.elf");
            File.WriteAllBytes(truncated, [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1]);
            Assert.Throws<InvalidDataException>(() => NativeBinary.Open(truncated));

            byte[] bytes = File.ReadAllBytes(NativeFixtureBuilder.Path);
            // e_machine = 3 (EM_386) while class remains ELF64 -> graceful rejection.
            bytes[0x12] = 3;
            bytes[0x13] = 0;
            string wrongMachine = Path.Combine(dir, "wrong-machine.elf");
            File.WriteAllBytes(wrongMachine, bytes);
            Assert.Throws<InvalidDataException>(() => NativeBinary.Open(wrongMachine));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
