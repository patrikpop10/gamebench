using System.Globalization;
using Anvil.IO;

namespace GameBench.Engine;

public enum IlOperandType
{
    InlineBrTarget,
    InlineField,
    InlineI,
    InlineI8,
    InlineMethod,
    InlineNone,
    InlinePhi,
    InlineR,
    InlineSig,
    InlineString,
    InlineSwitch,
    InlineTok,
    InlineType,
    InlineVar,
    ShortInlineBrTarget,
    ShortInlineI,
    ShortInlineR,
    ShortInlineVar,
}

public enum IlFlowControl
{
    Branch,
    Break,
    Call,
    Cond_Branch,
    Meta,
    Next,
    Phi,
    Return,
    Throw,
}

public sealed record IlOpCodeInfo(ushort Value, string Name, IlOperandType OperandType, IlFlowControl FlowControl);

/// <summary>Decoded IL instruction (operands parsed through Anvil BinReader).</summary>
public sealed class IlInstruction
{
    public int Offset { get; init; }
    public int Size { get; init; }
    public string OpCode { get; init; } = "";
    public IlOperandType OperandType { get; init; }
    public IlFlowControl FlowControl { get; init; }
    public string Operand { get; set; } = "";
    public int? TargetOffset { get; init; }
    public int[] Targets { get; init; } = [];
    public int Token { get; init; }
    public long IntValue { get; init; }
    public double FloatValue { get; init; }
    public string? Resolved { get; set; }
}

public static class IlDecoder
{
    private static readonly IlOpCodeInfo[] Entries =
    [
        new(0xFE00, "arglist", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE01, "ceq", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE02, "cgt", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE03, "cgt.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE04, "clt", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE05, "clt.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE06, "ldftn", IlOperandType.InlineMethod, IlFlowControl.Next),
        new(0xFE07, "ldvirtftn", IlOperandType.InlineMethod, IlFlowControl.Next),
        new(0xFE09, "ldarg", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0A, "ldarga", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0B, "starg", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0C, "ldloc", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0D, "ldloca", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0E, "stloc", IlOperandType.InlineVar, IlFlowControl.Next),
        new(0xFE0F, "localloc", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE11, "endfilter", IlOperandType.InlineNone, IlFlowControl.Return),
        new(0xFE12, "unaligned.", IlOperandType.ShortInlineI, IlFlowControl.Meta),
        new(0xFE13, "volatile.", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0xFE14, "tail.", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0xFE15, "initobj", IlOperandType.InlineType, IlFlowControl.Next),
        new(0xFE16, "constrained.", IlOperandType.InlineType, IlFlowControl.Meta),
        new(0xFE17, "cpblk", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE18, "initblk", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE1A, "rethrow", IlOperandType.InlineNone, IlFlowControl.Throw),
        new(0xFE1C, "sizeof", IlOperandType.InlineType, IlFlowControl.Next),
        new(0xFE1D, "refanytype", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0xFE1E, "readonly.", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x0000, "nop", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0001, "break", IlOperandType.InlineNone, IlFlowControl.Break),
        new(0x0002, "ldarg.0", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0003, "ldarg.1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0004, "ldarg.2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0005, "ldarg.3", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0006, "ldloc.0", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0007, "ldloc.1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0008, "ldloc.2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0009, "ldloc.3", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x000A, "stloc.0", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x000B, "stloc.1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x000C, "stloc.2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x000D, "stloc.3", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x000E, "ldarg.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x000F, "ldarga.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x0010, "starg.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x0011, "ldloc.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x0012, "ldloca.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x0013, "stloc.s", IlOperandType.ShortInlineVar, IlFlowControl.Next),
        new(0x0014, "ldnull", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0015, "ldc.i4.m1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0016, "ldc.i4.0", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0017, "ldc.i4.1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0018, "ldc.i4.2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0019, "ldc.i4.3", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001A, "ldc.i4.4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001B, "ldc.i4.5", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001C, "ldc.i4.6", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001D, "ldc.i4.7", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001E, "ldc.i4.8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x001F, "ldc.i4.s", IlOperandType.ShortInlineI, IlFlowControl.Next),
        new(0x0020, "ldc.i4", IlOperandType.InlineI, IlFlowControl.Next),
        new(0x0021, "ldc.i8", IlOperandType.InlineI8, IlFlowControl.Next),
        new(0x0022, "ldc.r4", IlOperandType.ShortInlineR, IlFlowControl.Next),
        new(0x0023, "ldc.r8", IlOperandType.InlineR, IlFlowControl.Next),
        new(0x0025, "dup", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0026, "pop", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0027, "jmp", IlOperandType.InlineMethod, IlFlowControl.Call),
        new(0x0028, "call", IlOperandType.InlineMethod, IlFlowControl.Call),
        new(0x0029, "calli", IlOperandType.InlineSig, IlFlowControl.Call),
        new(0x002A, "ret", IlOperandType.InlineNone, IlFlowControl.Return),
        new(0x002B, "br.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Branch),
        new(0x002C, "brfalse.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x002D, "brtrue.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x002E, "beq.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x002F, "bge.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0030, "bgt.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0031, "ble.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0032, "blt.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0033, "bne.un.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0034, "bge.un.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0035, "bgt.un.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0036, "ble.un.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0037, "blt.un.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0038, "br", IlOperandType.InlineBrTarget, IlFlowControl.Branch),
        new(0x0039, "brfalse", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003A, "brtrue", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003B, "beq", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003C, "bge", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003D, "bgt", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003E, "ble", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x003F, "blt", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0040, "bne.un", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0041, "bge.un", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0042, "bgt.un", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0043, "ble.un", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0044, "blt.un", IlOperandType.InlineBrTarget, IlFlowControl.Cond_Branch),
        new(0x0045, "switch", IlOperandType.InlineSwitch, IlFlowControl.Cond_Branch),
        new(0x0046, "ldind.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0047, "ldind.u1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0048, "ldind.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0049, "ldind.u2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004A, "ldind.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004B, "ldind.u4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004C, "ldind.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004D, "ldind.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004E, "ldind.r4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x004F, "ldind.r8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0050, "ldind.ref", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0051, "stind.ref", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0052, "stind.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0053, "stind.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0054, "stind.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0055, "stind.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0056, "stind.r4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0057, "stind.r8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0058, "add", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0059, "sub", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005A, "mul", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005B, "div", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005C, "div.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005D, "rem", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005E, "rem.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x005F, "and", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0060, "or", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0061, "xor", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0062, "shl", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0063, "shr", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0064, "shr.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0065, "neg", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0066, "not", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0067, "conv.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0068, "conv.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0069, "conv.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006A, "conv.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006B, "conv.r4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006C, "conv.r8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006D, "conv.u4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006E, "conv.u8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x006F, "callvirt", IlOperandType.InlineMethod, IlFlowControl.Call),
        new(0x0070, "cpobj", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0071, "ldobj", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0072, "ldstr", IlOperandType.InlineString, IlFlowControl.Next),
        new(0x0073, "newobj", IlOperandType.InlineMethod, IlFlowControl.Call),
        new(0x0074, "castclass", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0075, "isinst", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0076, "conv.r.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0079, "unbox", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x007A, "throw", IlOperandType.InlineNone, IlFlowControl.Throw),
        new(0x007B, "ldfld", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x007C, "ldflda", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x007D, "stfld", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x007E, "ldsfld", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x007F, "ldsflda", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x0080, "stsfld", IlOperandType.InlineField, IlFlowControl.Next),
        new(0x0081, "stobj", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0082, "conv.ovf.i1.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0083, "conv.ovf.i2.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0084, "conv.ovf.i4.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0085, "conv.ovf.i8.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0086, "conv.ovf.u1.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0087, "conv.ovf.u2.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0088, "conv.ovf.u4.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0089, "conv.ovf.u8.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x008A, "conv.ovf.i.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x008B, "conv.ovf.u.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x008C, "box", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x008D, "newarr", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x008E, "ldlen", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x008F, "ldelema", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x0090, "ldelem.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0091, "ldelem.u1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0092, "ldelem.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0093, "ldelem.u2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0094, "ldelem.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0095, "ldelem.u4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0096, "ldelem.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0097, "ldelem.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0098, "ldelem.r4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x0099, "ldelem.r8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009A, "ldelem.ref", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009B, "stelem.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009C, "stelem.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009D, "stelem.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009E, "stelem.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x009F, "stelem.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00A0, "stelem.r4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00A1, "stelem.r8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00A2, "stelem.ref", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00A3, "ldelem", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x00A4, "stelem", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x00A5, "unbox.any", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x00B3, "conv.ovf.i1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B4, "conv.ovf.u1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B5, "conv.ovf.i2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B6, "conv.ovf.u2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B7, "conv.ovf.i4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B8, "conv.ovf.u4", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00B9, "conv.ovf.i8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00BA, "conv.ovf.u8", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00C2, "refanyval", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x00C3, "ckfinite", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00C6, "mkrefany", IlOperandType.InlineType, IlFlowControl.Next),
        new(0x00D0, "ldtoken", IlOperandType.InlineTok, IlFlowControl.Next),
        new(0x00D1, "conv.u2", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D2, "conv.u1", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D3, "conv.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D4, "conv.ovf.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D5, "conv.ovf.u", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D6, "add.ovf", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D7, "add.ovf.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D8, "mul.ovf", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00D9, "mul.ovf.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00DA, "sub.ovf", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00DB, "sub.ovf.un", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00DC, "endfinally", IlOperandType.InlineNone, IlFlowControl.Return),
        new(0x00DD, "leave", IlOperandType.InlineBrTarget, IlFlowControl.Branch),
        new(0x00DE, "leave.s", IlOperandType.ShortInlineBrTarget, IlFlowControl.Branch),
        new(0x00DF, "stind.i", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00E0, "conv.u", IlOperandType.InlineNone, IlFlowControl.Next),
        new(0x00F8, "prefix7", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00F9, "prefix6", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FA, "prefix5", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FB, "prefix4", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FC, "prefix3", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FD, "prefix2", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FE, "prefix1", IlOperandType.InlineNone, IlFlowControl.Meta),
        new(0x00FF, "prefixref", IlOperandType.InlineNone, IlFlowControl.Meta),
    ];

    private static readonly Dictionary<ushort, IlOpCodeInfo> ByValue = BuildLookup();

    private static Dictionary<ushort, IlOpCodeInfo> BuildLookup()
    {
        var map = new Dictionary<ushort, IlOpCodeInfo>(Entries.Length);
        foreach (IlOpCodeInfo info in Entries)
            map[info.Value] = info;
        return map;
    }

    public static IlOpCodeInfo? Lookup(ushort value) =>
        ByValue.TryGetValue(value, out IlOpCodeInfo? info) ? info : null;

    public static List<IlInstruction> Decode(ReadOnlySpan<byte> il)
    {
        var result = new List<IlInstruction>();
        var reader = new BinReader(il, Endianness.Little);
        int length = il.Length;

        while (reader.Position < (nuint)length)
        {
            int offset = (int)reader.Position;
            byte first = reader.ReadByte();
            ushort value;
            if (first == 0xFE)
            {
                if (reader.Position >= (nuint)length)
                    throw new InvalidDataException($"Truncated two-byte IL opcode at IL_{offset:X4}.");
                value = (ushort)(0xFE00 | reader.ReadByte());
            }
            else
            {
                value = first;
            }

            IlOpCodeInfo info = Lookup(value)
                ?? throw new InvalidDataException($"Unknown IL opcode 0x{value:X4} at IL_{offset:X4}.");

            string operand = "";
            int? target = null;
            int[] targets = [];
            int token = 0;
            long intValue = 0;
            double floatValue = 0;

            switch (info.OperandType)
            {
                case IlOperandType.InlineNone:
                    break;
                case IlOperandType.ShortInlineI:
                {
                    sbyte v = reader.ReadSByte();
                    intValue = v;
                    operand = v.ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case IlOperandType.ShortInlineVar:
                {
                    byte v = reader.ReadByte();
                    intValue = v;
                    operand = v.ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case IlOperandType.InlineVar:
                {
                    ushort v = reader.ReadUInt16();
                    intValue = v;
                    operand = v.ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case IlOperandType.InlineI:
                {
                    int v = reader.ReadInt32();
                    intValue = v;
                    operand = v.ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case IlOperandType.InlineI8:
                {
                    long v = reader.ReadInt64();
                    intValue = v;
                    operand = v.ToString(CultureInfo.InvariantCulture) + "L";
                    break;
                }
                case IlOperandType.ShortInlineR:
                {
                    float v = reader.ReadFloat();
                    floatValue = v;
                    operand = v.ToString("R", CultureInfo.InvariantCulture) + "f";
                    break;
                }
                case IlOperandType.InlineR:
                {
                    double v = reader.ReadDouble();
                    floatValue = v;
                    operand = v.ToString("R", CultureInfo.InvariantCulture);
                    break;
                }
                case IlOperandType.ShortInlineBrTarget:
                {
                    sbyte delta = reader.ReadSByte();
                    target = (int)reader.Position + delta;
                    operand = $"IL_{target:X4}";
                    break;
                }
                case IlOperandType.InlineBrTarget:
                {
                    int delta = reader.ReadInt32();
                    target = (int)reader.Position + delta;
                    operand = $"IL_{target:X4}";
                    break;
                }
                case IlOperandType.InlineSwitch:
                {
                    uint count = reader.ReadUInt32();
                    long remaining = length - (long)reader.Position;
                    if (count > 100_000 || (long)count * 4 > remaining)
                        throw new InvalidDataException($"Invalid switch table size {count} at IL_{offset:X4}.");
                    int baseOffset = (int)reader.Position + (int)count * 4;
                    targets = new int[count];
                    for (int i = 0; i < targets.Length; i++)
                        targets[i] = baseOffset + reader.ReadInt32();
                    operand = string.Join(", ", targets.Select(t => $"IL_{t:X4}"));
                    break;
                }
                case IlOperandType.InlineString:
                case IlOperandType.InlineField:
                case IlOperandType.InlineMethod:
                case IlOperandType.InlineType:
                case IlOperandType.InlineTok:
                case IlOperandType.InlineSig:
                {
                    uint raw = reader.ReadUInt32();
                    token = unchecked((int)raw);
                    operand = $"0x{raw:X8}";
                    break;
                }
                default:
                    throw new InvalidDataException($"Unsupported IL operand type {info.OperandType} at IL_{offset:X4}.");
            }

            result.Add(new IlInstruction
            {
                Offset = offset,
                Size = (int)reader.Position - offset,
                OpCode = info.Name,
                OperandType = info.OperandType,
                FlowControl = info.FlowControl,
                Operand = operand,
                TargetOffset = target,
                Targets = targets,
                Token = token,
                IntValue = intValue,
                FloatValue = floatValue,
            });
        }

        return result;
    }
}
