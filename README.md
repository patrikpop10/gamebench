# GameBench (working name)

Local-first game workbench: **process memory scanner + decompiler + patch/recompile** for single-player games.
Design contract: [`docs/SPEC.md`](docs/SPEC.md); usage/runbook: [`docs/USAGE.md`](docs/USAGE.md).

Status right now: **M0 bridge + shell, M1 memory scanner, M2 watch/edit/freeze/snapshots/pointer scan implemented.**
M0: in-process Tauri ⇄ C# bridge + Vue shell. M1: process discovery/attach, `/proc/<pid>/maps`,
`process_vm_readv/writev`, typed/string/byte-pattern scans, refine predicates, progress/cancel/paging, Scanner UI.
M2: watchlist with edit + undo journal + freeze loop, saved tables, checksummed snapshot files + diff, pointer-chain
scan, Watchlist tab + Scanner additions, controlled fixture + tests. Decompiler/patch milestones (M3+) remain planned.

## What is in this repo

| Path | What |
|---|---|
| `docs/SPEC.md` | Product/architecture/milestone contract (M0–M2 implemented, M3+ planned) |
| `docs/USAGE.md` | Runbook: app, scanner, watchlist, snapshots, pointers, handlers, packaging, troubleshooting |
| `src/` | Vue 3 + Vite + TypeScript frontend (Bridge demo / Memory scanner / Watchlist tabs) |
| `src-tauri/` | Tauri 2 Rust shell; exposes `dotnet_invoke` and forwards C# events to the webview |
| `src-dotnet/GameBench.Backend/` | C# backend loaded by the Tauri host; app/scanner/watch/table/snapshot handlers |
| `src-dotnet/GameBench.Engine/` | Anvil-based engine: `ProcessSession`, `ScanEngine`, `ValueCodec`, `SnapshotStore`, `PointerScanner` |
| `tests/GameBench.Engine.Tests/` + `tests/GameBench.ScanFixture/` | Engine tests against a controlled child process (values, strings, pointer chain) |
| `tests/GameBench.Backend.Tests/` | Bridge-handler tests (`scanner.*`, `watch.*`, `tables.*`, snapshots, pointers) |

The reusable bridge lives in its own sibling repo: [`../tauri-csharp-bridge/`](../tauri-csharp-bridge/README.md)
(Rust host crate `rust/`, C# runtime `dotnet/TauriCSharpBridge/`, sample backend, tests, smoke script).

There is **no HTTP server and no second process**: Rust hosts the .NET runtime in-process through `hostfxr`,
sends JSON-RPC-style requests to C#, and forwards C# events to the Vue UI through Tauri events.

## Install a published release (Linux x86_64)

GitHub Actions publishes a release tarball (`gamebench-<version>-linux-x64.tar.gz` + `checksums.txt`) on
`v*` tags via [`.github/workflows/release.yml`](.github/workflows/release.yml). Install the latest release
with **curl** or **wget**:

```bash
curl -fsSL https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
# or:
wget -qO- https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
```

The installer resolves the latest `v*` release (or `--version v0.2.0`), downloads the tarball with curl/wget,
verifies its SHA-256 against `checksums.txt`, installs the binary + backend into
`${XDG_DATA_HOME:-~/.local/share}/gamebench/`, links `~/.local/bin/gamebench`, adds that folder to PATH
(opt out with `--no-path`) and smoke-checks `gamebench --version`.

```bash
curl -fsSL .../install.sh | bash -s -- --version v0.2.0 --no-path
# other options:
#   --dir DIR        install dir for gamebench + dotnet/ (default ~/.local/share/gamebench)
#   --bin-dir DIR    symlink location (default ~/.local/bin)
#   --downloader NAME force curl or wget
#   --uninstall      remove installed files + symlink
#   --help
```

**Runtime requirements on the target machine:** Linux x86-64, a glibc distro (CI builds on Ubuntu 24.04),
WebKitGTK 4.1 (`webkit2gtk-4.1` on Arch/Manjaro, `libwebkit2gtk-4.1-0` on Debian/Ubuntu; dev headers only
needed to build), and the .NET 11 runtime (`Microsoft.NETCore.App 11.x` — the C# backend is hosted through
`hostfxr`). No .NET SDK, compiler, Node, or Rust is needed to run the release. `gamebench --version` /
`gamebench --help` work without opening the GUI.

### Linux permission for scanning separately-launched games

Linux `kernel.yama.ptrace_scope` defaults to `1` on many distros (including Manjaro): a process may only read
its own children. GameBench is a separate process from your game, so `Attach`/`Scan` will report permission
denied until you allow same-user attach:

```bash
# temporary (reset with =1 when done):
sudo sysctl kernel.yama.ptrace_scope=0
# or grant the capability to the installed binary (re-apply after reinstall/update):
sudo setcap cap_sys_ptrace+ep ~/.local/share/gamebench/gamebench
```

The scanner UI explains this on attach/scan failures and the installer prints a note when ptrace_scope is not 0.
For Proton/Wine/Flatpak games, the process list shows the **command line** (filter matches it) and auto-refreshes
every 5 seconds — press **Refresh list** if you just launched the game.

## Run from source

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

The scanner engine lives in `src-dotnet/GameBench.Engine/` and is built on **AnvilSharp.Toolkit 0.1.3**:
`Anvil.Simd.SimdSpan` for byte/pattern search, `Anvil.Collections.MpMcRing` for scan job distribution,
`Anvil.Memory.NativePool` for chunk buffers, and `Anvil.Interop.DynamicLibrary` for libc
`process_vm_readv/process_vm_writev`. Scanner bridge methods (M1):

| Method | Purpose |
|---|---|
| `scanner.processes` | list local Linux processes (`{pid, name}`) |
| `scanner.attach` | open `/proc/<pid>/maps`; return region/size summary |
| `scanner.scan` | start a scan (`pid`, `valueType`, `value`, `maxResults`, `operationId?`) |
| `scanner.refine` | refine a session (`sessionId`, `compare`, optional `value` for exact) |
| `scanner.page` | page through stored session hits (`sessionId`, `offset`, `limit`) |
| `scanner.cancel` | cancel a running operation (`operationId`) |
| `scanner.release` | drop a scan session (`sessionId`) |
| `scanner.pointerScan` | exact aligned pointer chains to `targetAddress` (`maxDepth`, `maxResults`, `operationId?`) |
| `scanner.snapshot.save` | save current numeric scan hits + live values to a checksummed `.gbs` file (`sessionId`, `label?`) |
| `scanner.snapshot.list` / `diff` / `delete` | list snapshots, diff two (`a`,`b`), delete one (`id`) |
| `watch.list` / `add` / `setValue` / `freeze` / `undo` / `remove` / `clear` | live watchlist with undo journal + freeze loop |
| `tables.list` / `save` / `load` / `delete` | local saved watchlist tables |

Progress is emitted as the Tauri event `scanner.progress`
(`{ kind, operationId, sessionId, workDone, workTotal, hitCount }`; `kind` = `scan`/`refine`/`pointer`). Value types: `U8/I8/U16/I16/U32/I32/U64/I64/F32/F64`,
`Utf8String`, `Utf16String`, `BytePattern` (hex tokens with `?`/`??`/`*` wildcards). Refine compares: `Exact`,
`Changed`, `Unchanged`, `Increased`, `Decreased` (non-`Exact` requires a numeric scan).

**M2 behavior:** watchlist editing/freezing works on numeric types; edits record an undo journal (latest edit
reverts via `watch.undo`, and undoing also clears freeze on that item); freeze writes the frozen value every ~50 ms
and reports per-item errors. Tables are JSON under `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/tables/`;
snapshots are binary `GBS1` files with CRC32 validation under `.../snapshots/` (atomic temp-file replace on save).
Snapshots/diff require a numeric scan session and read the live value of each hit at save time. Pointer scan checks
8-byte aligned words in writable readable regions (depth 1–8, maxResults ≤ 500, cancellable; progress kind `pointer`).

## Tests / checks

```bash
dotnet build GameBench.slnx
dotnet test GameBench.slnx             # 14 engine tests + 7 backend handler tests = 21
npm run build                          # vue-tsc + vite build
cargo check --manifest-path src-tauri/Cargo.toml
bash ../tauri-csharp-bridge/scripts/smoke.sh
```

The scanner/watch tests spawn `GameBench.ScanFixture` (a child process with known values/strings/patterns/pointer
chain in a 64 KiB native block: u32 `0x13579BDF` at `base+0x100`, UTF-8 marker +0x200, UTF-16 +0x280,
`DE AD ?? EF` +0x300, f32/f64 +0x400/+0x408, pointer chain `base+0x610 → base+0x600 → base+0x100`) and exercise
real `process_vm_readv/writev`.
