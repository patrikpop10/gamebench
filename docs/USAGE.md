# GameBench — How to use

This repo currently contains the **M0 desktop shell**: a Tauri 2 + Vue 3 UI talking to a C# backend through the
reusable [`../tauri-csharp-bridge`](../tauri-csharp-bridge/README.md) project. The decompiler / memory-scanner
engines are parked behind the design contract in [`SPEC.md`](SPEC.md) and are not implemented yet.

## 1. Prerequisites

- Linux desktop (developed on Hyprland/Wayland) with Tauri's WebKitGTK dependencies installed
  (`webkit2gtk-4.1`, GTK 3; same host packages as the sibling `docu-atlas` app).
- **Node.js + npm** for the Vue frontend.
- **.NET 11 SDK/runtime** — `dotnet --list-runtimes` must include `Microsoft.NETCore.App 11.x`.
- **Rust + Cargo** (the checked-in `src-tauri/Cargo.lock` is pinned for rustc 1.94).
- The bridge repo checked out next to this one:
  ```
  projects/
    gamebench/
    tauri-csharp-bridge/
  ```
  `src-tauri/Cargo.toml` and `GameBench.Backend.csproj` reference it by relative path.

## 2. Run the app

```bash
cd gamebench
npm install          # first time only
npm run tauri dev
```

What happens:

1. `beforeDevCommand` runs `dotnet build src-dotnet/GameBench.Backend/GameBench.Backend.csproj`, which writes
   `GameBench.Backend.dll` + runtime config + `TauriCSharpBridge.dll` into
   `src-tauri/target/debug/dotnet/`.
2. Vite starts the frontend on `http://localhost:1420`.
3. Tauri starts the Rust binary from `src-tauri/target/debug/`; at startup `src-tauri/src/lib.rs` finds the
   sibling `dotnet/` folder, initializes the in-process .NET runtime through `hostfxr`, and calls
   `RegisterEmit` so C# can push events to the webview.
4. The Vue UI opens. No HTTP server or sidecar process is created.

If the app cannot find the backend, point Rust at a specific folder explicitly:

```bash
GAMEBENCH_DOTNET_DIR=/absolute/path/to/dotnet npm run tauri dev
```

## 3. Use the demo shell

The M0 UI exercises the bridge:

- **Backend card** — shows `app.info` from C# (runtime, .NET version, OS, PID). `Refresh` re-queries it;
  `Ping C#` calls `app.ping` and shows round-trip time + timestamp.
- **Request → C# → UI** — typing a message and pressing `Echo via C#` calls `app.echo` with
  `{ message, sentAt }` and prints the JSON returned by C#.
- **Events from C#** — `Start ticker` calls `demo.startTicker`; C# emits a `demo.tick` event every 500 ms via
  `BridgeRuntime.Emit`, Rust forwards it as a Tauri event, and the Vue list updates live. `Stop` calls
  `demo.stopTicker`.

## 4. Where to change things

| Goal | File |
|---|---|
| UI / demo panels | `src/App.vue`, `src/style.css` |
| Frontend bridge helpers/types | `src/lib/bridge.ts` |
| Add/change backend handlers | `src-dotnet/GameBench.Backend/BackendHandlers.cs` |
| Native entry points (`Invoke`/`Free`/`RegisterEmit`) | `src-dotnet/GameBench.Backend/BridgeEntry.cs` |
| Tauri command + dotnet-dir resolution + event forwarding | `src-tauri/src/lib.rs` |
| Tauri config (dev/build commands, window, resources) | `src-tauri/tauri.conf.json` |
| Reusable bridge internals | `../tauri-csharp-bridge/` (own repo, own docs/usage) |

### Add a request handler

1. Register it in `BackendHandlers.CreateRouter()` (`src-dotnet/GameBench.Backend/BackendHandlers.cs`):

   ```csharp
   .On("scanner.hello", parameters =>
   {
       var name = parameters?["name"]?.GetValue<string>() ?? "world";
       return new JsonObject
       {
           ["greeting"] = $"hello {name}",
           ["processId"] = Environment.ProcessId,
       };
   })
   ```

2. Rebuild the backend (`dotnet build GameBench.slnx`) or let `npm run tauri dev` do it.
3. Call it from Vue (`src/App.vue` or a new component):

   ```ts
   import { call } from "./lib/bridge";

   const result = await call<{ greeting: string; processId: number }>(
     "scanner.hello",
     { name: "game" },
   );
   ```

   If the handler throws, `call()` rejects with the C# error message (rendered as an error response by the
   bridge runtime). Parameters may be any JSON value; handlers receive a `JsonNode?`.

### Emit an event from C#

```csharp
using TauriCSharpBridge;

BridgeRuntime.Emit("scanner.progress", new JsonObject
{
    ["done"] = 42,
    ["total"] = 100,
});
```

Listen in Vue and unsubscribe when the component unmounts:

```ts
import { onEvent, type TickEvent } from "./lib/bridge";

const unlisten = await onEvent<TickEvent>("demo.tick", (payload) => {
  console.log("tick", payload.count);
});
// later: unlisten();
```

Long-running handlers should return quickly or emit progress events; the bridge already runs Tauri `dotnet_invoke`
calls on a blocking thread pool so the UI thread stays responsive. See
[`../tauri-csharp-bridge/docs/USAGE.md`](../tauri-csharp-bridge/docs/USAGE.md) for contract details, error shapes,
threading notes, and packaging guidance.

## 5. Build and check without launching the GUI

```bash
dotnet build GameBench.slnx                    # C# backend + bridge reference
npm run build                                  # vue-tsc typecheck + vite production build
cargo check --manifest-path src-tauri/Cargo.toml
bash ../tauri-csharp-bridge/scripts/smoke.sh   # standalone bridge round-trip test
```

Release packaging (framework-dependent .NET runtime required on the target machine):

```bash
npm run tauri build
```

`beforeBuildCommand` builds the backend in Release into `src-tauri/target/release/dotnet/`, and the csproj also
stages it into `src-tauri/resources/dotnet/`, which Tauri bundles as the `dotnet/` resource directory. Rust checks
the folder next to the executable first, then the bundled resource directory, then `GAMEBENCH_DOTNET_DIR`.

## 6. Troubleshooting

- **`could not find GameBench.Backend.dll; looked in: ...`** — the backend has not been built or the sibling
  bridge/backend path is wrong. Run `dotnet build src-dotnet/GameBench.Backend/GameBench.Backend.csproj`, or set
  `GAMEBENCH_DOTNET_DIR` to a folder containing `GameBench.Backend.dll` and
  `GameBench.Backend.runtimeconfig.json`.
- **hostfxr / runtime initialization error** — install/select the .NET 11 runtime matching the generated
  `GameBench.Backend.runtimeconfig.json` (`dotnet --list-runtimes`).
- **Bridge method not found** — rebuild the backend after editing `BackendHandlers.cs`; method names are
  case-sensitive.
- **Port 1420 already in use** — Vite uses `strictPort`; stop the other process (or adjust `vite.config.ts`
  and `devUrl` together).
- **Blank/white window on Hyprland/NVIDIA** — `src-tauri/src/main.rs` already sets the same WebKitGTK/NVIDIA
  environment workarounds as `docu-atlas`; if it still happens, check the terminal output for WebKit errors.
- **Need stack traces on bridge errors** — run with `TAURI_CSHARP_BRIDGE_DEBUG=1`.

## 7. Project status

- M0 bridge + Vue shell: **done**.
- Parked next implementation: M1 memory scanner core (`ProcessSession`, `/proc/<pid>/maps`, typed/pattern scan,
  refine, killable test target) — see [`SPEC.md`](SPEC.md) §4 and §7.
