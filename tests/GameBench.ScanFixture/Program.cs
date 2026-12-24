using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

// Controlled target process for GameBench.Engine tests.
// Allocates a native block with known values, prints "READY <pid> 0x<base>" and waits for stdin EOF.

const int Size = 64 * 1024;
nint basePtr = Marshal.AllocHGlobal(Size);
try
{
    unsafe
    {
        Span<byte> memory = new((void*)basePtr, Size);
        memory.Clear();

        BinaryPrimitives.WriteUInt32LittleEndian(memory.Slice(0x100), 0x13579BDF);
        BinaryPrimitives.WriteUInt32LittleEndian(memory.Slice(0x104), 0x2468ACE0);
        BinaryPrimitives.WriteUInt64LittleEndian(memory.Slice(0x108), 0xFEDCBA9876543210);

        byte[] marker = Encoding.UTF8.GetBytes("GameBenchUniqMarker-7f3a");
        marker.CopyTo(memory.Slice(0x200));

        byte[] utf16 = Encoding.Unicode.GetBytes("GameBenchUTF16-91c2");
        utf16.CopyTo(memory.Slice(0x280));

        memory[0x300] = 0xDE;
        memory[0x301] = 0xAD;
        memory[0x302] = 0x12;
        memory[0x303] = 0xEF;
        memory[0x304] = 0x34;
        memory[0x305] = 0x56;

        BinaryPrimitives.WriteSingleLittleEndian(memory.Slice(0x400), 123.5f);
        BinaryPrimitives.WriteDoubleLittleEndian(memory.Slice(0x408), 456.75);

        // Pointer chain: [base+0x610] -> base+0x600 -> base+0x100
        BinaryPrimitives.WriteUInt64LittleEndian(memory.Slice(0x600), unchecked((ulong)(basePtr + 0x100)));
        BinaryPrimitives.WriteUInt64LittleEndian(memory.Slice(0x610), unchecked((ulong)(basePtr + 0x600)));
    }

    Console.WriteLine($"READY {Environment.ProcessId} 0x{basePtr:X}");
    Console.Out.Flush();

    while (Console.In.ReadLine() is not null)
    {
    }
}
finally
{
    Marshal.FreeHGlobal(basePtr);
}
