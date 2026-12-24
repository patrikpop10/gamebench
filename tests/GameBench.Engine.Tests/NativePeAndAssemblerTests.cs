using GameBench.Engine;
using Xunit;

namespace GameBench.Engine.Tests;

public class NativePeAndAssemblerTests
{
    [Fact]
    public void X64Assembler_AssemblesCommonPatchesLabelsAndTrampolines()
    {
        AssemblyResult result = X64Assembler.Assemble("mov eax, 42\nret", 0x401000);
        Assert.True(result.Success, result.Error);
        Assert.Equal("b82a000000c3", Convert.ToHexString(result.Bytes).ToLowerInvariant());

        AssemblyResult labeled = X64Assembler.Assemble("start:\nnop\njmp start\nret", 0x1000);
        Assert.True(labeled.Success, labeled.Error);
        Assert.Equal("90e9faffffffc3", Convert.ToHexString(labeled.Bytes).ToLowerInvariant());

        Assert.True(X64Assembler.TryParseHexBytes("B8 2A 00 00 00 C3", out byte[] hex, out _));
        Assert.Equal("b82a000000c3", Convert.ToHexString(hex).ToLowerInvariant());
        Assert.False(X64Assembler.TryParseHexBytes("B8 2A 0", out _, out string error));
        Assert.Contains("even", error, StringComparison.OrdinalIgnoreCase);

        byte[] trampoline = X64Assembler.BuildAbsoluteJump(0x0000000140002000);
        Assert.Equal(14, trampoline.Length);
        Assert.Equal(0xFF, trampoline[0]);
        Assert.Equal(0x25, trampoline[1]);

        AssemblyResult bad = X64Assembler.Assemble("definitely_not_an_opcode eax, 1");
        Assert.False(bad.Success);
        Assert.Contains("unsupported mnemonic", bad.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PeBinary_ParsesSectionsEntryExportsStringsAndPatchMapping()
    {
        string path = NativeFixtureBuilder.PePath;
        using PeBinary pe = PeBinary.Open(path);
        Assert.Equal("PE32+", pe.Info.Format);
        Assert.Equal("x86-64", pe.Info.Machine);
        Assert.Equal(0x140000000UL, pe.ImageBase);
        Assert.NotEqual(0U, pe.AddressOfEntryPoint);
        Assert.Contains(pe.Sections, s => s.Name == ".text" && s.Executable);
        Assert.Contains(pe.Exports, e => e.Name == "add" && e.Va == pe.ImageBase + e.Rva);
        Assert.Contains(pe.Exports, e => e.Name == "mul");
        Assert.Contains(pe.Strings, s => s.Value == "GameBench PE fixture");
        IReadOnlyList<PeEntryInstructionInfo> entry = pe.DecodeEntry(16);
        Assert.NotEmpty(entry);
        Assert.Equal(pe.ImageBase + pe.AddressOfEntryPoint, entry[0].Address);

        PeExportInfo add = pe.Exports.First(e => e.Name == "add");
        Assert.True(pe.TryMapExecutableFileOffset(add.Va, 6, out long offset, out string location));
        Assert.True(offset > 0);
        Assert.Equal(".text", location);
        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(bytes.AsSpan((int)offset, 6).ToArray(), pe.ReadBytes(add.Va, 6));
    }

    [Fact]
    public void PeBinary_RejectsMalformedFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gamebench-pe-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string text = Path.Combine(dir, "text.exe");
            File.WriteAllText(text, "not a PE file");
            Assert.Throws<InvalidDataException>(() => PeBinary.Open(text));

            byte[] bytes = File.ReadAllBytes(NativeFixtureBuilder.PePath);
            string truncated = Path.Combine(dir, "truncated.exe");
            File.WriteAllBytes(truncated, bytes[..Math.Min(128, bytes.Length)]);
            Assert.Throws<InvalidDataException>(() => PeBinary.Open(truncated));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
