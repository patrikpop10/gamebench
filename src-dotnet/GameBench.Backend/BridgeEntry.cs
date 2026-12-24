using System.Runtime.InteropServices;
using System.Text;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>
/// Native entry points called from Rust through hostfxr (see bridge/tauri-csharp-bridge).
/// </summary>
public static unsafe class BridgeEntry
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>
    /// Request/response entry point. Writes the UTF-8 response length to <paramref name="responseLength"/>
    /// and returns a buffer owned by the caller (release it with <see cref="Free"/>).
    /// </summary>
    [UnmanagedCallersOnly]
    public static byte* Invoke(byte* requestPtr, int requestLength, int* responseLength)
    {
        EnsureInitialized();

        try
        {
            var request = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(requestPtr, requestLength));
            var response = BridgeRuntime.ProcessRequest(request);
            return Allocate(response, responseLength);
        }
        catch (Exception ex)
        {
            return Allocate(BridgeRuntime.FormatFatalError(ex), responseLength);
        }
    }

    /// <summary>Frees a buffer returned by <see cref="Invoke"/>.</summary>
    [UnmanagedCallersOnly]
    public static void Free(byte* ptr)
    {
        if (ptr != null)
            Marshal.FreeHGlobal((IntPtr)ptr);
    }

    /// <summary>Registers the Rust emit callback for C# -&gt; UI events.</summary>
    [UnmanagedCallersOnly]
    public static void RegisterEmit(IntPtr callbackPtr)
    {
        EnsureInitialized();
        BridgeRuntime.SetEmitCallback(callbackPtr);
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (InitLock)
        {
            if (_initialized)
                return;

            BridgeRuntime.SetRouter(BackendHandlers.CreateRouter());
            _initialized = true;
        }
    }

    private static byte* Allocate(string text, int* responseLength)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var ptr = (byte*)Marshal.AllocHGlobal(bytes.Length);
        if (bytes.Length > 0)
            Marshal.Copy(bytes, 0, (IntPtr)ptr, bytes.Length);

        *responseLength = bytes.Length;
        return ptr;
    }
}
