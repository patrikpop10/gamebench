using System.Globalization;

namespace GameBench.Engine;

/// <summary>Numeric value parsing/formatting shared by scanning, watches, snapshots and pointer results.</summary>
public static class ValueCodec
{
    public static bool IsNumericType(ScanValueType type) =>
        type is ScanValueType.U8 or ScanValueType.I8 or ScanValueType.U16 or ScanValueType.I16
            or ScanValueType.U32 or ScanValueType.I32 or ScanValueType.U64 or ScanValueType.I64
            or ScanValueType.F32 or ScanValueType.F64;

    public static int NumericWidth(ScanValueType type) => type switch
    {
        ScanValueType.U8 or ScanValueType.I8 => 1,
        ScanValueType.U16 or ScanValueType.I16 => 2,
        ScanValueType.U32 or ScanValueType.I32 or ScanValueType.F32 => 4,
        ScanValueType.U64 or ScanValueType.I64 or ScanValueType.F64 => 8,
        _ => throw new ArgumentException($"Type {type} is not numeric.", nameof(type)),
    };

    public static ulong ParseNumeric(ScanValueType type, string valueText)
    {
        if (string.IsNullOrWhiteSpace(valueText))
            throw new ArgumentException("Numeric value must not be empty.", nameof(valueText));

        string text = valueText.Trim();
        ulong raw = type switch
        {
            ScanValueType.U8 => ParseUnsigned(text, byte.MaxValue, type),
            ScanValueType.I8 => unchecked((ulong)(byte)ParseSigned(text, sbyte.MinValue, sbyte.MaxValue, type)),
            ScanValueType.U16 => ParseUnsigned(text, ushort.MaxValue, type),
            ScanValueType.I16 => unchecked((ulong)(ushort)ParseSigned(text, short.MinValue, short.MaxValue, type)),
            ScanValueType.U32 => ParseUnsigned(text, uint.MaxValue, type),
            ScanValueType.I32 => unchecked((ulong)(uint)ParseSigned(text, int.MinValue, int.MaxValue, type)),
            ScanValueType.U64 => ParseUnsigned64(text, type),
            ScanValueType.I64 => unchecked((ulong)ParseSigned64(text, type)),
            ScanValueType.F32 => ParseFloat(text, type),
            ScanValueType.F64 => ParseDouble(text, type),
            _ => throw new ArgumentException($"Type {type} is not numeric.", nameof(type)),
        };

        int width = NumericWidth(type);
        return MaskRaw(raw, width);
    }

    public static string FormatNumeric(ScanValueType type, ulong raw)
    {
        int width = NumericWidth(type);
        raw = MaskRaw(raw, width);
        return type switch
        {
            ScanValueType.U8 => ((byte)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I8 => unchecked((sbyte)(byte)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U16 => ((ushort)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I16 => unchecked((short)(ushort)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U32 => ((uint)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.I32 => unchecked((int)(uint)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.U64 => raw.ToString(CultureInfo.InvariantCulture),
            ScanValueType.I64 => unchecked((long)raw).ToString(CultureInfo.InvariantCulture),
            ScanValueType.F32 => BitConverter.UInt32BitsToSingle((uint)raw).ToString("R", CultureInfo.InvariantCulture),
            ScanValueType.F64 => BitConverter.Int64BitsToDouble(unchecked((long)raw)).ToString("R", CultureInfo.InvariantCulture),
            _ => throw new ArgumentException($"Type {type} is not numeric.", nameof(type)),
        };
    }

    public static byte[] NumericToBytes(ScanValueType type, ulong raw)
    {
        int width = NumericWidth(type);
        raw = MaskRaw(raw, width);
        byte[] bytes = new byte[width];
        for (int i = 0; i < width; i++)
            bytes[i] = (byte)(raw >> (8 * i));
        return bytes;
    }

    public static ulong ReadRaw(ReadOnlySpan<byte> bytes, int width)
    {
        if (width <= 0 || width > 8)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (bytes.Length < width)
            throw new ArgumentException("Buffer is shorter than the numeric width.", nameof(bytes));

        ulong raw = 0;
        for (int i = width - 1; i >= 0; i--)
            raw = (raw << 8) | bytes[i];
        return MaskRaw(raw, width);
    }

    public static ulong MaskRaw(ulong raw, int width) =>
        width >= 8 ? raw : raw & ((1UL << (width * 8)) - 1);

    private static ulong ParseUnsigned(string text, ulong max, ScanValueType type)
    {
        if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value) || value > max)
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        return value;
    }

    private static ulong ParseUnsigned64(string text, ScanValueType type)
    {
        if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value))
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        return value;
    }

    private static long ParseSigned(string text, long min, long max, ScanValueType type)
    {
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ||
            value < min || value > max)
        {
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        }
        return value;
    }

    private static long ParseSigned64(string text, ScanValueType type)
    {
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        return value;
    }

    private static ulong ParseFloat(string text, ScanValueType type)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        return BitConverter.SingleToUInt32Bits(f);
    }

    private static ulong ParseDouble(string text, ScanValueType type)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            throw new ArgumentException($"Value '{text}' is not a valid {type}.", nameof(text));
        return unchecked((ulong)BitConverter.DoubleToInt64Bits(d));
    }
}
