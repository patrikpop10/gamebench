using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using TauriCSharpBridge;

namespace GameBench.Backend;

/// <summary>Demo handlers proving the bridge. Real GameBench engine handlers plug in here after M0.</summary>
public static class BackendHandlers
{
    private static readonly object TickerLock = new();
    private static Timer? _ticker;
    private static long _tickCount;

    public static BridgeRouter CreateRouter() =>
        new BridgeRouter()
            .On("app.ping", static _ => new JsonObject
            {
                ["pong"] = true,
                ["timeUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            })
            .On("app.info", static _ => new JsonObject
            {
                ["name"] = "GameBench",
                ["bridge"] = "tauri-csharp-bridge",
                ["dotnetVersion"] = Environment.Version.ToString(),
                ["runtime"] = RuntimeInformation.FrameworkDescription,
                ["os"] = RuntimeInformation.OSDescription,
                ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
                ["processId"] = Environment.ProcessId,
            })
            .On("app.echo", static parameters => parameters?.DeepClone())
            .On("demo.startTicker", static _ => StartTicker())
            .On("demo.stopTicker", static _ => StopTicker());

    private static JsonNode StartTicker()
    {
        lock (TickerLock)
        {
            if (_ticker is null)
            {
                _ticker = new Timer(
                    static _ =>
                    {
                        long count = Interlocked.Increment(ref _tickCount);
                        BridgeRuntime.Emit("demo.tick", new JsonObject
                        {
                            ["count"] = count,
                            ["timeUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                        });
                    },
                    state: null,
                    dueTime: TimeSpan.FromMilliseconds(500),
                    period: TimeSpan.FromMilliseconds(500));
            }
        }

        return new JsonObject { ["running"] = true };
    }

    private static JsonNode StopTicker()
    {
        lock (TickerLock)
        {
            _ticker?.Dispose();
            _ticker = null;
        }

        return new JsonObject { ["running"] = false };
    }
}
