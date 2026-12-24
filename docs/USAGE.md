# GameBench — How to use

This repo currently contains the **M0 desktop shell + M1 memory scanner core**: a Tauri 2 + Vue 3 UI talking to a
C# backend through the reusable [`../tauri-csharp-bridge`](../tauri-csharp-bridge/README.md) project, plus an
Anvil-based scanner engine (`GameBench.Engine`). The decompiler/patch milestones are parked behind the design
contract in [`SPEC.md`](SPEC.md).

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
- **Linux process permissions** for the scanner: same-user `process_vm_readv` access (the `yama` ptrace rules
  allow a parent process to read its children; for an arbitrary app, check
  `cat /proc/sys/kernel/yama/ptrace_scope` — `0` allows same-user attach; `1` requires being the parent or
  `CAP_SYS_PTRACE`). The test suite scans its own child fixture, so tests work without changing `ptrace_scope`.

### Install a published release instead of building (curl / wget)

If you just want to run GameBench on Linux x86-64, install the latest GitHub release (published by
`.github/workflows/release.yml` on `v*` tags) into `~/.local/share/gamebench` + `~/.local/bin/gamebench`:

```bash
curl -fsSL https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
# or with wget:
wget -qO- https://raw.githubusercontent.com/patrikpop10/gamebench/main/scripts/install.sh | bash
```

Options: `--version v0.1.3` (pin a release; tag or bare version), `--dir DIR`, `--bin-dir DIR`, `--no-path`,
`--downloader curl|wget`, `--release-url URL` (mirror/testing; requires `--version`), `--uninstall`, `--help`.
The installer verifies SHA-256 against `checksums.txt`, requires Linux x86-64 + `tar` + `sha256sum`/`shasum`,
and smoke-checks `gamebench --version`. The installed app still needs the **.NET 11 runtime**
(`Microsoft.NETCore.App 11.x`) and **WebKitGTK 4.1** (`webkit2gtk-4.1` on Arch/Manjaro or
`libwebkit2gtk-4.1-0` on Debian/Ubuntu) on the machine; release builds are made on Ubuntu 24.04 (glibc 2.39).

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

## 3. Use the bridge demo tab

The **Bridge demo** tab exercises the Tauri ⇄ C# bridge:

- **Backend card** — shows `app.info` from C# (runtime, .NET version, OS, PID). `Refresh` re-queries it;
  `Ping C#` calls `app.ping` and shows round-trip time + timestamp.
- **Request → C# → UI** — typing a message and pressing `Echo via C#` calls `app.echo` with
  `{ message, sentAt }` and prints the JSON returned by C#.
- **Events from C#** — `Start ticker` calls `demo.startTicker`; C# emits a `demo.tick` event every 500 ms via
  `BridgeRuntime.Emit`, Rust forwards it as a Tauri event, and the Vue list updates live. `Stop` calls
  `demo.stopTicker`.

## 4. Use the memory scanner tab

1. Switch to **Memory scanner** in the top tabs.
2. **Process**: `Refresh list` loads local Linux PIDs/names; filter by name/pid, pick a process, press `Attach`.
   The summary shows readable region count and readable bytes; errors (missing process, permission denied) appear
   inline.
3. **Scan**: choose a value type (`U8/I8/U16/I16/U32/I32/U64/I64/F32/F64`, `Utf8String`, `Utf16String`,
   `BytePattern`), enter a value and `Max hits` (default 2000, capped at 100000), press `Scan memory`.
   - Byte patterns accept hex tokens separated by spaces with wildcards: `DE AD ?? EF`, `48 8B ? 05`.
   - A progress bar streams `scanner.progress` events; `Cancel` calls `scanner.cancel` for the running
     `operationId`.
   - The results panel shows address/value hits; when `hitCount` exceeds the initial preview, use `Load more`
     (`scanner.page`) to append pages.
4. **Refine**: with an active session, choose `Exact`, `Changed`, `Unchanged`, `Increased` or `Decreased`.
   `Exact` uses the editable value field (pre-filled after the initial scan); the others compare each hit's
   current value to its value at the previous scan (numeric types only). `Clear results` releases the session.
5. Typical workflow: scan for a known value (e.g. current health/ammo/gold), change events in-game, refine with
   `Changed` or `Increased`/`Decreased` until a small address list remains, then snapshot/edit what you need.

The M1 scanner UI is **read-only** (scan/refine). The engine already exposes `ProcessSession.WriteMemory`
(`process_vm_writev`) and the backend keeps a scan session per window; freeze/watch/snapshot-file/pointer-scan
UI and editing controls are the planned M2 work. Scans operate on every readable region reported by
`/proc/<pid>/maps`; large processes are scanned in 4 MiB chunks across worker threads with chunk-overlap
handling for matches crossing boundaries.

## 5. Where to change things

| Goal | File |
|---|---|
| UI / demo panels | `src/App.vue`, `src/components/ScannerView.vue`, `src/style.css` |
| Frontend bridge helpers/types | `src/lib/bridge.ts` |
| Add/change backend handlers | `src-dotnet/GameBench.Backend/BackendHandlers.cs`, `ScannerHandlers.cs` |
| Scanner service (sessions/ops/progress/page) | `src-dotnet/GameBench.Backend/ScannerService.cs` |
| Process session (maps + libc read/write) | `src-dotnet/GameBench.Engine/ProcessSession.cs` |
| Scan engine (SIMD search, worker rings, refine) | `src-dotnet/GameBench.Engine/ScanEngine.cs`, `ScanModels.cs` |
| Native entry points (`Invoke`/`Free`/`RegisterEmit`) | `src-dotnet/GameBench.Backend/BridgeEntry.cs` |
| Tauri command + dotnet-dir resolution + event forwarding | `src-tauri/src/lib.rs` |
| Tauri config (dev/build commands, window, resources) | `src-tauri/tauri.conf.json` |
| Controlled test target | `tests/GameBench.ScanFixture/Program.cs` |
| Scanner tests | `tests/GameBench.Engine.Tests/`, `tests/GameBench.Backend.Tests/` |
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

## 6. Build and check without launching the GUI

```bash
dotnet build GameBench.slnx                    # engine + backend + tests
dotnet test GameBench.slnx                     # scanner engine + handler tests (real child fixture)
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

## 7. Troubleshooting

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
- **`Could not read any memory from process … (errno=14)` / empty scan on a process that has readable regions** —
  usually Linux permission: `kernel.yama.ptrace_scope=1` only allows reading child processes. Same-user attach:
  `sudo sysctl kernel.yama.ptrace_scope=0` (restore with `=1`) or
  `sudo setcap cap_sys_ptrace+ep ~/.local/share/gamebench/gamebench` (re-apply after reinstall/update).
  `Attach` probes memory access up front and returns the actionable permission message (errno 1/13); refine
  does the same if hits become unreadable.
- **Game is running but not in the process list** — the list refreshes every 5 seconds while the tab is visible,
  or press `Refresh list`. Process `comm` names are truncated to 15 chars; the list/display also includes
  `/proc/<pid>/cmdline`, and the filter matches command-line paths (useful for Proton/Wine/Flatpak games).
- **`Process … no longer exists`** — the game exited (or crashed) after attach; relaunch it and attach again.
- **`Could not read any memory from process …`** — `process_vm_readv` was denied for all regions. Use the same
  user as the target, check `ptrace_scope`/`CAP_SYS_PTRACE`, and note that protected/anti-cheat processes will
  refuse. The fixture tests spawn their target as a child, which works under scope `1`.
- **`Value '…' is not a valid U32` / invalid byte pattern** — numeric values are decimal integers (no `0x` prefix)
  unless you use `BytePattern` (hex tokens like `DE AD ?? EF`); floats accept invariant decimal/scientific forms.
- **`Unknown scan session`** — the session was released or the backend restarted (window reload); run `Scan` again.
- **Scan is slow or returns huge hit counts** — scanning covers all readable regions; narrow the value type, scan
  for a more distinctive value/pattern, or raise/lower `Max hits` to see truncation. Cancel stops the operation.

## 8. Project status

- **M0 bridge + Vue shell: done** (reusable bridge lives in `../tauri-csharp-bridge/`).
- **M1 memory scanner core: done** — `ProcessSession` (`/proc` discovery/maps + `process_vm_readv/writev` via
  Anvil `DynamicLibrary`), `ScanEngine` (`Anvil.Simd.SimdSpan` pattern search, `MpMcRing` job workers,
  `NativePool` buffers, typed/string/byte-pattern scans, refine predicates, cancel/progress), scanner handlers +
  `ScannerView.vue`, controlled fixture and 13 tests across engine/backend suites.
- **M1.1 release fixes (0.1.3 → 0.1.3):** Tauri `custom-protocol` feature so the release binary embeds the
  frontend (fixes `Could not connect to localhost: Connection refused`); process list now includes
  `/proc/<pid>/cmdline` and auto-refreshes every 5s; early attach memory-access probe + actionable
  yama `ptrace_scope` / `CAP_SYS_PTRACE` errors; installer prints ptrace_scope note.
- **Release pipeline: done (workflow)** — `.github/workflows/release.yml` on `v*` tags runs tests, builds the
  Tauri release binary + C# backend, packages `gamebench-<version>-linux-x64.tar.gz` + `checksums.txt`,
  publishes the GitHub Release, and verifies `scripts/install.sh` through raw curl/wget one-liners
  (`--downloader curl` / `--downloader wget`), latest resolution, and `--uninstall`. Tag version must match
  `src-tauri/Cargo.toml`, `package.json` and `src-tauri/tauri.conf.json`.
- **Next (M2)**: watch/freeze/edit with undo journal, snapshot files + diff, saved tables, pointer scan; then
  M3/M4 managed decompiler and M5/M6 native decompiler/patch milestones per [`SPEC.md`](SPEC.md).
