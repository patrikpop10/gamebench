# GameBench (working name)

Local-first game workbench: **process memory scanner + decompiler + patch/recompile** for single-player games.
The product spec is parked in [`docs/SPEC.md`](docs/SPEC.md); usage/runbook: [`docs/USAGE.md`](docs/USAGE.md).

Status right now: **M0 — Tauri ⇄ C# bridge + Vue shell** (the decompiler/memory-scanner engines are deliberately
not implemented yet).

## What is in this repo

| Path | What |
|---|---|
| `docs/SPEC.md` | Product/architecture/milestone contract for the game workbench (parked) |
| `src/` | Vue 3 + Vite + TypeScript frontend |
| `src-tauri/` | Tauri 2 Rust shell; exposes `dotnet_invoke` and forwards C# events to the webview |
| `src-dotnet/GameBench.Backend/` | C# backend loaded by the Tauri host; demo handlers live in `BackendHandlers.cs` |

The reusable bridge lives in its own sibling repo: [`../tauri-csharp-bridge/`](../tauri-csharp-bridge/README.md)
(Rust host crate `rust/`, C# runtime `dotnet/TauriCSharpBridge/`, sample backend, tests, smoke script).

There is **no HTTP server and no second process**: Rust hosts the .NET runtime in-process through `hostfxr`,
sends JSON-RPC-style requests to C#, and forwards C# events to the Vue UI through Tauri events.

## Run

```bash
npm install                # first time only
npm run tauri dev          # builds C# backend, starts Vite, launches the Tauri window
```

Prerequisite: the .NET 11 runtime/SDK (`dotnet --list-runtimes` should show `Microsoft.NETCore.App 11.x`).

`npm run tauri dev` runs the configured `beforeDevCommand`, which builds
`src-dotnet/GameBench.Backend/GameBench.Backend.csproj` into `src-tauri/target/debug/dotnet/` and then starts Vite.
Rust resolves that folder from the executable's directory in dev, or from the bundled `dotnet/` resource in release.
Override with `GAMEBENCH_DOTNET_DIR=/path/to/dotnet` if needed.

## Bridge smoke test (no GUI required)

The reusable bridge repo ships its own sample backend + smoke test:

```bash
bash ../tauri-csharp-bridge/scripts/smoke.sh
```

## Bridge contract (M0)

Frontend:

```ts
import { call, onEvent } from "./lib/bridge";

const info = await call<AppInfo>("app.info");
const unlisten = await onEvent<TickEvent>("demo.tick", (p) => console.log(p));
```

- Request: `{ "method": "app.echo", "params": { ... } }` — `params` optional.
- Success response: `{ "ok": true, "data": ... }`
- Error response: `{ "ok": false, "error": "..." }`
- Tauri command: `dotnet_invoke(method, params)` → resolves with `data`, rejects with `error`.
- Events: C# calls `BridgeRuntime.Emit("demo.tick", jsonNode)`, Rust emits a Tauri event with that name and the
  JSON payload as a parsed value.

### Adding a C# handler

1. Register it in `src-dotnet/GameBench.Backend/BackendHandlers.cs`:
   ```csharp
   .On("scanner.attach", parameters => { ... return new JsonObject { ... }; })
   ```
2. Call it from Vue with `call("scanner.attach", { pid: 1234 })`.
3. For long-running work, keep the handler free of UI concerns; Tauri runs bridge calls on a blocking thread pool.
   Emit progress via `BridgeRuntime.Emit(...)` and listen in Vue with `onEvent(...)`.

Later, when the memory scanner engine exists, it will be a separate Anvil-based library/process behind these same handlers.

## Tests / checks

```bash
dotnet build GameBench.slnx
npm run build                         # vue-tsc + vite build
cargo check --manifest-path src-tauri/Cargo.toml
bash ../tauri-csharp-bridge/scripts/smoke.sh
```
