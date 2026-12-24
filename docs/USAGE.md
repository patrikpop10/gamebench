# GameBench — How to use

This repo contains **M0–M7**: M0 bridge, M1 memory scanner, M2 watch/snapshots/pointers, M3 managed decompiler,
M4 managed edit/compile/apply + method links, M5 native ELF decompiler-lite, M6 native live patch/debug/modules, and
M7 PE/Proton analysis + polish. It is a Tauri 2 + Vue 3 UI (three tabs: Memory scanner / Watchlist / Decompiler;
Bridge demo removed) talking to a C# backend through the reusable
[`../tauri-csharp-bridge`](../tauri-csharp-bridge/README.md) project, plus an Anvil-based scanner + native analysis
engine (`GameBench.Engine`) and Roslyn + Mono.Cecil compiler/patcher (`GameBench.Compiler`).

## 1. Prerequisites

- Linux desktop (developed on Hyprland/Wayland) with Tauri's WebKitGTK dependencies installed
  (`webkit2gtk-4.1`, GTK 3; same host packages as the sibling `docu-atlas` app).
- **Node.js + npm** for the Vue frontend.
- **.NET 11 SDK/runtime** — `dotnet --list-runtimes` must include `Microsoft.NETCore.App 11.x`.
- **C compiler for tests/modules** — tests build the native C fixtures with `gcc` or `clang`; PE fixture tests also
  need `clang` targeting `x86_64-pc-windows-msvc` + `lld-link` (Ubuntu packages `clang`, `lld`, `build-essential`).
  Runtime mod compilation (`mod.compile`) uses system `gcc`/`clang` if installed; the release itself does not bundle
  a compiler.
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

Options: `--version v0.7.0` (pin a release; tag or bare version), `--dir DIR`, `--bin-dir DIR`, `--no-path`,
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

## 3. Bridge (Bridge demo tab removed)

The M0 **Bridge demo** tab was removed in v0.7.0; GameBench now opens directly on the Scanner with three tabs
(Memory scanner / Watchlist / Decompiler). The in-process Tauri ⇄ C# bridge remains fully active for every feature
and is still covered by backend handler tests and the standalone `../tauri-csharp-bridge/scripts/smoke.sh` probe.

## 4. Use the memory scanner tab

1. GameBench opens on **Memory scanner**.
2. **Choose your game**: `Refresh` loads local Linux processes (the list also refreshes every 5 seconds). Likely
   games (Steam `/steamapps/common/` paths, Unity processes) sort first and are tagged `[likely game]`; filtering
   matches display name, executable, command line and pid, and auto-selects the first visible match. Steam/Proton
   launcher helpers (`reaper`, `pressure-vessel`, `srt-bwrap`, `pv-adverb`, `steam-runtime-*`) are hidden by
   default — tick **Show launcher helpers** if needed. **Choosing a process attaches automatically** and shows
   `✓ Memory access OK` with region/byte counts; **Re-check access** repeats the probe.
3. **Find a value**: type what you see in the game into one box — a number (`100`), percentage (`37%`), range
   (`36.5..37.5`), text (`PlayerName`) or hex byte pattern (`48 8B ? 05`) — and press **Find value** (or Enter).
   GameBench detects the format, memory scope and plausible storage types automatically (shown as plain-language
   chips, e.g. whole number / 32-bit decimal / percent variants, or UTF-8/UTF-16 text; numbers scan writable memory
   by default, text/patterns scan all readable memory). No value-type or scope knowledge is required.
   - **Advanced scan options** (collapsed) still expose manual value type, memory scope, `Max hits` (default 50,000,
     capped at 100,000), typed `Scan as … only`, and one-click percentage helpers (`int`, `float range`,
     `double range`, `int×100`).
   - Numeric values accept a plain value (`37`), percent syntax (`37%` → `37` for integer types or `0.37` for
     F32/F64), or an inclusive **range** (`36.5..37.5`, `36..38`) for rounded/sliding values. Range scans check every
     byte offset so they are slower than exact SIMD scans; keep ranges narrow.
   - **Writable only** (default for numbers) skips executable/read-only memory, removing most false hits for mutable
     values (health, ammo, gold, timers). Use **All readable memory** for string constants or patterns (automatic
     for detected text/byte patterns).
   - Byte patterns accept hex tokens separated by spaces with wildcards: `DE AD ?? EF`, `48 8B ? 05`.
   - A progress bar streams `scanner.progress` events; `Cancel` calls `scanner.cancel` for the running
     `operationId`.
   - A dismissible **Quick start** card at the top summarises the workflow (dismissal is remembered locally).
4. **Change it in the game**: each candidate storage type keeps its own session/hits/history. Switch to the game,
   change the value (spend gold, take damage, pause a timer), then press the prominent
   **I changed it — narrow down** button — it applies `Changed` across every candidate type and focuses the most
   narrowed-down type. If you know the new value shown in the game, type it in **New value shown in the game** and
   press **Use new value** instead (`Exact` across all candidate types). Repeat until only a few addresses remain.
   - **Check live values** re-reads every numeric hit (`scanner.refreshValues`) without discarding addresses,
     updates the baseline, and highlights changed rows in green. **Undo refine** steps back (up to 20 steps per
     session; across all types with `Undo refine (all types)`).
   - **Advanced refine options** (collapsed) still expose `Unchanged`, `Increased`, `Decreased`, per-type quick
     refine, compare-mode selection, and manual `Refine hits`.
   - The results table shows address, **Region** (process mapping path or `anon (perms)`), value and actions, with
     a filter box and **Changed only** toggle over loaded rows; when `hitCount` exceeds the preview use `Load more`
     (`scanner.page`) to append pages. The header shows which process was scanned; a launcher helper warns.
   - **Watch** on a result row adds it to the Watchlist and the confirmation has an **Open Watchlist** button. The
     watched row starts with a generated label you can rename.
5. **Typical loop**: scan for a known current value (e.g. health = 100), change it in the game, press
   **I changed it — narrow down** (or enter the new value), repeat; use **Check live values** to see which
   addresses move, or take a snapshot and diff before/after. Once a small address list remains, use **Watch**,
   pointer scan, or snapshots.
   - **Capped (truncated) scans:** if the initial scan hit `Max hits`, addresses beyond the cap were never stored,
     so refining cannot recover them. Use **Set Max hits to 100,000** (opens advanced options) or scan for a rarer
     value, then press **Find value** again. Common values like `35` often need this.
   - **0 candidates left** shows a checklist: undo the refine and raise Max hits; verify the scanned process is the
     `[likely game]` pid; use the new-value box or Advanced scan options for another type; rescan if the save
     reloaded/moved the object.
   - Tip: if you don't know the current value, scan for a distinctive related number or use snapshots/diff on a
     narrower candidate set; unknown-initial-value full-memory scans are not implemented yet.

### 4.0 Make a simple mod (no reverse-engineering knowledge) — Megabonk example

The Memory scanner + Watchlist value flow works on any running game process, including IL2CPP games such as
**Megabonk** (native Linux or the game process under Proton/Wine). No value types, addresses or assembly are
needed.

Example: lock gold (or health/ammo) in Megabonk:

1. Launch Megabonk, open GameBench, and pick the `[likely game]` process in step 1 (it attaches automatically).
2. Note the current gold shown in Megabonk (for example `245`). Type `245` into **What value do you see in the
   game?** and press **Find value**.
3. Go back to Megabonk and spend or earn some gold. Return to GameBench and press **I changed it — narrow down**.
   You can also type the new amount shown in the game and press **Use new value**.
4. Repeat until only a few addresses remain. Use the result filter, **Check live values** (changed rows are
   highlighted green) and try changing the value again to identify the right address.
5. On the matching row press **Lock value** — GameBench watches that address and keeps rewriting it at the current
   value while the game runs (one-click “infinite” gold/health). For a specific amount instead, press **Watch**,
   open **Watchlist**, type the amount (for example `999999`) and press **Set** (or tick **Lock value** there).
   Labels in Watchlist let you name entries (e.g. “Megabonk gold”).

The same steps work for health, ammo, timers and other displayed numbers. Live locks are runtime mods: unlocking or
closing the game stops them, and a save/reload may move addresses (scan again, or use pointer scan/tables).

### 4.1 Watchlist tab — edit, undo, freeze, saved tables

Click **Watch** on any result row to add that address to the watchlist (numeric scan types only). The confirmation
has an **Open Watchlist** button; opening the Watchlist tab immediately refreshes it.

- **Address labels**: each row has an editable label input (placeholder `Add a label (e.g. Gold)`); typing a label
  and pressing Enter or leaving the field saves it (`watch.setNotes`), and the label is included in saved tables.
- **Current value** refreshes automatically (~1 s poll; watch item errors show next to the address).
- **Edit**: type a value and press `Set`; every write records an undo entry. **Undo last edit** (or
  `watch.undo {id}`) restores the previous raw value and clears freeze on that item so the restored value is not
  immediately overwritten.
- **Freeze** checkbox starts/stops a ~20 Hz background write loop that keeps the value pinned; it writes
  immediately on enable (optionally using the value you typed via `watch.freeze {id, enabled, value}`).
- **Remove** drops an address; **Clear all** resets the watchlist + undo journal. An empty watchlist has a
  **Go to Memory scanner** button.
- **Saved tables**: type a name and `Save table` writes a JSON file to
  `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/tables/`; **Load** restores entries (and tries to read
  current values) and **Delete** removes the file. Saves are atomic (temp file + rename). For a restarted process,
  pick the running game from the **Load into which running game?** dropdown (fed by `scanner.processes`; default
  keeps the saved PID) instead of typing a PID. A watch item linked to a decompiled method saves its
  assembly path/metadata tokens too; linked entries show **Open in Decompiler** and **Unlink** buttons.

### 4.2 Pointer scan

From the **Memory scanner** tab, click **Pointers** on a result row (or type a `/proc` address in the pointer
card). Choose `Max depth` (1–8) and `Max chains` (≤ 500) and run `Find pointers`. The engine scans 8-byte
aligned words in writable readable memory for exact pointer values equal to the previous level's pointer slot,
building chains ordered deepest-base → nearest-target → target. Results show each chain's addresses, depth, and
the base address's region path; progress streams as `scanner.progress` `kind: "pointer"` and `Cancel` works.
Exact-pointer depth-1/limit caveats: only aligned pointers in writable regions; high depths/many results are
capped by `maxResults`.

### 4.3 Snapshots & diff

For a **numeric** scan session, the Snapshots card in the Memory scanner tab can `Save snapshot` with a label.
The backend reads the live value of every hit address and writes a checksummed `GBS1` file under
`.../data/snapshots/<id>.gbs` (magic/version/pid/type/timestamp/label/entries + CRC32; atomic temp-file replace).
`Refresh snapshots` lists saved files; pick **Before (A)** and **After (B)** and press `Diff A → B` to see
changed (address, old, new), added, and removed entries (first 500 preview each with totals). `Delete` removes a
snapshot file. Corrupted/truncated files fail CRC validation instead of being silently accepted.

The watchlist edits values through `process_vm_writev`; scans still cover all readable regions reported by
`/proc/<pid>/maps` in 4 MiB chunks across worker threads (chunk overlap handles boundary matches). Snapshot/diff
and watch editing require numeric value types (`U8/I8/U16/I16/U32/I32/U64/I64/F32/F64`).

## 5. Where to change things

| Goal | File |
|---|---|
| UI / demo panels | `src/App.vue`, `src/components/ScannerView.vue`, `src/components/WatchlistView.vue`, `src/components/DecompilerView.vue`, `src/style.css` |
| Frontend bridge helpers/types + tab navigation | `src/lib/bridge.ts`, `src/lib/navigation.ts` |
| Add/change backend handlers | `src-dotnet/GameBench.Backend/BackendHandlers.cs`, `ScannerHandlers.cs`, `WatchHandlers.cs`, `DecompilerHandlers.cs` |
| Scanner service (sessions/ops/progress/page/pointer/snapshots) | `src-dotnet/GameBench.Backend/ScannerService.cs` |
| Watchlist service (edit/undo/freeze/tables) | `src-dotnet/GameBench.Backend/WatchService.cs`, `StoragePaths.cs` |
| Decompiler service (loaded assemblies + JSON) | `src-dotnet/GameBench.Backend/DecompilerService.cs` |
| Patch service (compile preview, apply, backup/journal, revert) | `src-dotnet/GameBench.Backend/PatchService.cs` |
| Process session (maps + libc read/write) | `src-dotnet/GameBench.Engine/ProcessSession.cs` |
| Scan engine (SIMD search, worker rings, refine) | `src-dotnet/GameBench.Engine/ScanEngine.cs`, `ScanModels.cs` |
| Value parsing/formatting | `src-dotnet/GameBench.Engine/ValueCodec.cs` |
| Snapshot GBS1 store + diff | `src-dotnet/GameBench.Engine/SnapshotStore.cs` |
| Pointer chain search | `src-dotnet/GameBench.Engine/PointerScanner.cs` |
| Managed metadata/IL reader + decompiler | `src-dotnet/GameBench.Engine/ManagedAssembly.cs`, `IlDecoder.cs`, `CSharpDecompiler.cs`, `TypeNameProvider.cs`, `ManagedModels.cs` |
| Roslyn stub compiler + Mono.Cecil method-body patcher | `src-dotnet/GameBench.Compiler/CSharpMethodCompiler.cs`, `MethodBodyPatcher.cs`, `CompileModels.cs` |
| Native entry points (`Invoke`/`Free`/`RegisterEmit`) | `src-dotnet/GameBench.Backend/BridgeEntry.cs` |
| Tauri command + dotnet-dir resolution + event forwarding | `src-tauri/src/lib.rs` |
| Tauri config (dev/build commands, window, resources) | `src-tauri/tauri.conf.json` |
| Controlled process/decompiler fixtures | `tests/GameBench.ScanFixture/Program.cs`, `tests/GameBench.DecompilerFixture/Player.cs` |
| Engine/backend tests | `tests/GameBench.Engine.Tests/`, `tests/GameBench.Backend.Tests/` |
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
dotnet test GameBench.slnx                     # 32 engine + 26 backend tests (scanner/watch/corpus/patch/discovery/native ELF/PE/patch/debug/mod; needs gcc, clang, lld-link)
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
- **Game is running but not in the process list / the list shows `reaper` and `Unity Main Thread`** — Steam Linux
  Runtime wrappers (`reaper`, `pressure-vessel`, `srt-bwrap`, `pv-adverb`, `steam-runtime-*`) share the game path on
  their command line and are now hidden by default; tick **Show launcher helpers** to reveal them. The actual game
  process is tagged `[likely game]` and displayed using its executable name (e.g. `Go Next.x86_64`) with the
  truncated comm (`Unity Main Thre`) as an alias. The list refreshes every 5 seconds while the tab is visible, or
  press `Refresh list`. Filtering matches display name, executable, command line and pid.
- **`Process … no longer exists`** — the game exited (or crashed) after attach; relaunch it and attach again.
- **`Could not read any memory from process …`** — `process_vm_readv` was denied for all regions. Use the same
  user as the target, check `ptrace_scope`/`CAP_SYS_PTRACE`, and note that protected/anti-cheat processes will
  refuse. The fixture tests spawn their target as a child, which works under scope `1`.
- **`Value '…' is not a valid U32` / invalid byte pattern** — numeric values are decimal integers (no `0x` prefix)
  unless you use `BytePattern` (hex tokens like `DE AD ?? EF`); floats accept invariant decimal/scientific forms.
- **`Unknown scan session`** — the session was released or the backend restarted (window reload); run `Scan` again.
- **Scan is slow or returns huge hit counts** — scanning covers all readable regions; narrow the value type/scope,
  scan for a more distinctive value/pattern, or raise/lower `Max hits`. Cancel stops the operation.
- **Smart scan shows groups but no values change after Refresh values** — confirm the Results header shows the game
  process (`Go Next.x86_64`), make sure you changed the value in-game *after* the Smart scan, and press Refresh
  values again. If all groups show 0 hits initially, try `All readable memory`, raise Max hits, or use the new
  displayed value. Smart scan runs its candidate scans sequentially (typically 3–6 passes), so progress streams
  `smart · <label>`; Cancel stops it. Groups are independent sessions; Snapshot/diff saves the focused group and
  Watch/Pointers use the focused group's type.
- **Finding a percentage value (e.g. 37%)** — the displayed `37%` may be stored as `int 37` (0..100), `float 0.37`
  or `double 0.37` (0..1), or a scaled integer such as `3700` (0..10000). Use the **percentage helper** buttons under
  the Value field: they fill type + value/range and scan immediately. Because displays round, the float/double helper
  scans a narrow range (`0.365..0.375`) instead of only exact `0.37`. After scanning, change the percentage in-game,
  press **Refresh values** and refine with `Changed`/`Increased`. Manual range syntax (`min..max`, e.g. `0.36..0.38`)
  also works for sliders/progress bars whose value moves between reads.
- **Increases/decreases refine returns 0 results even though the value changed** — check the amber truncation
  warning first: the default initial scan cap is 50,000 hits, and if it was reached the real address may never have
  been kept (common for small values like gold `35`). Click **Undo refine**, set `Max hits` to 100,000 (or scan for a
  rarer value such as the new `53` or a larger spend/earn), and scan again. Also confirm the Results header shows
  `Go Next.x86_64 (pid …)` and not a Steam `reaper` launcher, and that the value type matches the game field
  (`U32`/`I32` for integers, `F32`/`F64` for floats). **Refresh values** on the initial hit list highlights any
  rows that moved before you refine; if the real address was in the list it turns green and shows `53`.
- **Watch edit/freeze says permission denied** — same `process_vm_readv/writev` ptrace rules as scanning; use the
  `ptrace_scope`/`CAP_SYS_PTRACE` fixes above. If the process exited, watch rows show a per-item error until you
  clear/remove them (freeze loop retries and reports errors).
- **Freeze/Undo behavior** — undo restores the previous value and clears freeze on that item to avoid the freeze
  loop overwriting the restore. Freezing writes the frozen value every ~50 ms; editing while frozen updates the
  frozen value to the new value.
- **Saved tables/snapshots** — stored under `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}` (`tables/*.json`,
  `snapshots/*.gbs`); set `GAMEBENCH_DATA_DIR` before launching `gamebench` to relocate. Loading a table with no
  PID uses the saved PID; use the PID override field after a game restart (addresses may still move due to ASLR —
  use pointer scan). Corrupt snapshot files fail CRC on load/list and are skipped in the listing.
- **Snapshot/diff says numeric only** — snapshots currently support numeric scan sessions (`U8…F64`), not string
  or byte-pattern sessions.
- **Writable-only scan returns nothing** — the value may live in read-only data (metadata/rodata) or a mapping
  without `w`; switch **Memory scope** to `All readable memory`. Time-varying game state (health/ammo/timers) is
  normally in writable heap/data, so start there.
- **Refresh values / quick filters are disabled** — they require a numeric scan session (`U8…F64`); for
  `Utf8String`, `Utf16String` or `BytePattern`, use **Exact** refine. Refresh values reports unreadable hits
  separately instead of failing the whole scan; permission failures still surface with the yama hints above.
- **Undo refine says nothing to undo** — history is per scan session (up to 20 steps); a fresh `Scan memory`
  creates a new session/history. Undo restores the scan's stored values/baseline only; it does not revert writes
  made to the game process.
- **Pointer scan returns nothing** — only 8-byte aligned exact pointers in writable readable regions are searched;
  raise depth, check the target address, and remember pointers inside non-writable/module mappings are not
  sources.
- **Decompiler cannot open a file** — for the managed workbench enter a `.dll`/`.exe` (not directory) with CLI
  metadata; native ELF `.so`/executables must be opened in the **Native ELF workbench** (or click **Open ELF** from
  discovery). **Unity IL2CPP** games like Go Next have `GameAssembly.so` + `il2cpp_data` and no `Managed/*.dll`;
  open the ELF files there (M5 subset analysis). PE native `.exe` will be handled later (M7). Use **Open from a
  running game → Find game binaries** to discover candidates automatically. Mono/Unity games expose
  `.../GameName_Data/Managed/Assembly-CSharp.dll` with a `managed .NET` chip. Readable permissions only.
- **Native patch/debug/mod errors** — ptrace operations follow `kernel.yama.ptrace_scope` / `CAP_SYS_PTRACE`
  rules (same as scanning); attaching to a non-child game needs `sudo sysctl kernel.yama.ptrace_scope=0` or setcap.
  Breakpoints/watchpoints need a stopped traced thread; multi-thread games may stop only the attached thread. Live
  process patches vanish when the target exits; disk patches/reverts verify current/backup SHA-256 and refuse
  out-of-order reverts. Mod compile needs `gcc` or `clang` installed at runtime; injection uses remote `dlopen` and
  is best-effort on cooperative single-thread targets. PE analysis is file-based; Wine/Proton live process support
  is limited.
- **Native ELF says unsupported instructions / approximated** — the decoder/lifter covers common compiler output
  (moves/LEA/ALU/cmp/test/jcc/call/ret/shifts/groups); rare/SSE/vector/indirect patterns become explicit comments
  and `db`/unsupported rows with `N approximated`; the assembly table always shows the decoded stream. Function
  analysis is capped (1000 functions/512 blocks/function) for the lite milestone; no full type recovery, jump-table
  switching, persistent disk analysis cache, or native patching yet (M6).
- **Switching tabs clears the attached process / scan / loaded assembly** — fixed in v0.5.1: tab views stay mounted
  (hidden with `v-show`) instead of unmounting, so Scanner preserves the selected/attached process, scan session,
  hits and settings; Decompiler keeps the open assembly and discovery; Watchlist keeps loaded watches; background
  polling pauses while its tab is not visible.
- **Decompiled output has `// unsupported` comments or `goto IL_xxxx;`** — expected for the M3 subset: branch/loop
  structure is labels+goto, and array/string-interpolation/rare IL opcodes are approximated and annotated.
  Metadata/signatures come from the in-box metadata reader; IL listing shows the exact decoded instructions.
- **Find callers returns none for cross-assembly calls** — xrefs are intra-assembly MethodDef-token matches in M3
  (calls to other assemblies/MemberRefs not resolved back to this definition).
- **Edit & compile says editing is unsupported / stub errors** — M4 only edits non-generic methods on non-generic
  class/struct types without abstract/interface members; `ref struct`, nested types, delegates/interfaces/enums and
  `calli`/function-pointer IL are refused or annotated. Compiler diagnostics are mapped back to the edited snippet
  lines (stub lines filtered). If a game type references another game assembly, extra references can be added via
  the compiler API; the UI currently compiles against the target DLL's folder + .NET runtime assemblies.
- **Apply patch fails with a write error** — the DLL may be read-only or owned by another user/package; make it
  writable first. Patching writes an atomic temp file + rename in the same directory and saves a backup under
  `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/patches/backups/`; the journal is
  `patches/journal.jsonl`.
- **Revert refuses with “modified after this patch”** — stack rule: revert newer patches first (the check compares
  the current DLL SHA-256 with the patch's recorded patched hash). Revert also checks the backup hash before
  overwriting the DLL. Corrupt/non-JSON journal lines are skipped when listing patches.
- **Patch had no visible in-game effect** — the game process already loaded the original DLL into memory; restart
  it so the patched DLL is loaded. Hot-load/injection is a later milestone. Strongly-named/signed game assemblies
  may reject a modified file in strict runtimes; this is not handled yet.
- **Edit template shows `goto IL_xxxx` or `// unsupported`** — the pre-filled template derives from the M3
  decompiler subset; for methods with approximated IL, replace the body with valid C# and use **Preview compile**
  before applying. Local variables in decompiled output are `v0…`; rename them in the edit snippet as needed.

## 8. Use the Decompiler, edit & patch workbench (M3–M5)

1. Switch to **Decompiler** in the top tabs.
2. **Open from a running game (recommended)** — pick the game process (filter, likely games sorted first, launcher
   helpers hidden). GameBench **discovers binaries automatically** when you pick a process (the list refreshes every
   5 seconds while the tab is visible; **Refresh processes** / **Find game binaries** repeats it). Discovery calls
   `decompiler.discover` and resolves the executable (`/proc/<pid>/exe`), game folder, mapped/game-folder
   `.dll`/`.exe`/top-level `.so` files and Unity `*_Data/Managed` folders; each candidate is probed for managed
   .NET metadata and shown with a `C# / .NET assembly` or `native compiled` chip plus source/size/relative path.
   Press the highlighted **Open recommended: <file>** button for a one-click open (prefers `Assembly-CSharp.dll`
   for managed games, `GameAssembly.so` for IL2CPP/native games, otherwise the executable or first PE), or use the
   per-candidate **Open .NET / Open ELF / Open PE** buttons. **IL2CPP/native games** (for example Go Next:
   `GameAssembly.so` + `il2cpp_data`, no Managed DLLs) show a clear notice and open in the Native ELF workbench.
3. **Manual file fallback** — enter any local game file path (managed `.dll`/`.exe`, native ELF `.so`/executable,
   or Windows PE `.exe`/`.dll`; dev/test fixture:
   `tests/GameBench.DecompilerFixture/bin/Debug/net11.0/GameBench.DecompilerFixture.dll`) and press **Open file**.
   GameBench detects the format automatically (`.so` → native ELF; `.dll`/`.exe` tries .NET then PE; unknown tries
   all three) and opens the matching workbench. The card shows assembly name/version/module, type/method/field
   counts, full path.
4. Browse **Types** (filterable/paginated) or use **Search** to match type names and method names across the
   assembly. Clicking a type loads its fields and method list; clicking a method decompiles it.
5. Method view shows:
   - **C-like pseudocode** block (`supported subset` vs `N approximated` chip; unsupported IL annotated),
   - **Find callers** (xrefs within this assembly; click a caller to jump/decompile it),
   - **IL** table (offset `IL_xxxx`, opcode, resolved operand: branch label, string literal, type/method/field name,
     numeric value/switch targets).
6. `Close` disposes the loaded assembly mapping. Analysis maps files read-only; no game process is required.
7. **Native ELF workbench (M5)** — open a Linux x86-64 executable/`.so` with **Open file** / **Open recommended**
   (or **Open ELF** from a discovered game). The card shows file/type/machine/entry, sections/segments/symbols/
   relocations, imports (name + PLT stub), and analysis counts. **Native functions** lists recovered functions (symbols, entry point, and call
   targets; filter by name/address); clicking one shows best-effort pseudo-C with `supported subset` vs
   `N approximated` chip, calls/strings, xrefs/callers, CFG block successors, and the full assembly table
   (address/bytes/instruction/note). Unsupported/unknown x86-64 encodings appear as explicit `db` rows with notes,
   never guessed. **Native strings** lists filterable printable `.rodata` strings. `Close` disposes the mapped ELF
   and its per-binary analysis cache. This is a deterministic subset decompiler (like the managed subset), not a
   full decompiler/recompiler or a patch engine; native live patching/debugging/modules are M6.
8. **Edit & compile**: click **Edit & compile** on a method. The editor is pre-filled with a full C# method
   declaration (`editTemplate`): the decompiled body for supported methods, or a `throw new
   NotImplementedException();` skeleton for approximated methods. Edit the method and press **Preview compile**
   to see Roslyn diagnostics mapped to your snippet lines (stub lines hidden), then **Apply patch to DLL** with an
   optional note. Only that method body is recompiled against a generated stub of the declaring type and patched
   into the DLL; other methods/types are untouched.
9. **Backups, journal, revert**: before writing, the original DLL is copied to
   `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/patches/backups/<patchId>-<dll>`. The patched DLL is written
   atomically (temp file + rename in the DLL folder), then a JSONL record is appended to
   `.../patches/journal.jsonl` with patch id, timestamp, assembly path, type/method token + signature, backup path,
   original/patched SHA-256, and note. **Patch history** lists records for the open assembly (`active`/`reverted`)
   and **Revert** restores the backup after verifying both the backup hash and that the current DLL still matches
   the patch's patched hash (revert newer patches first). Mapped assemblies reload automatically; **restart the
   game** for a running process to pick up the patched file.
10. **Decompiled ↔ live memory links**: click **Link to watch…** in a method view, pick a watched address, and
   press **Link** (`watch.linkMethod`). The watch item stores `{assemblyName, assemblyPath, typeName, typeToken,
   methodToken, signature}` (also persisted in saved tables). In **Watchlist**, a linked row shows its signature and
   **Open in Decompiler** (switches tabs, opens the assembly path, and decompiles the method) plus **Unlink**.
   You can also create watch items from a running process first, then link them here.

### 8.1 Native patches, live debugger, mod modules, PE (M6/M7)

These panels appear inside a collapsed **Advanced native tools** section once a native ELF or PE is open (debug/mod
panels appear with a native binary loaded; patch target can also be live process memory). They are optional and
require low-level knowledge; normal browsing works without expanding the section:

- **Native patch & journal** — choose target `Open native ELF` / `Open PE file` / `Live process memory`, enter an
  address (hex VA/RVA for files, hex VA for process memory), write simple assembler (`mov eax, 42`, `ret`, `nop`,
  `xor eax,eax`, `jmp label`, `call target`, `je/jne/...`, `db` bytes; labels + relative branches) or raw hex bytes.
  **Assemble preview** shows bytes; **Apply patch** writes atomically with backup + journal
  `patches/native-journal.jsonl`; **Revert** verifies the backup/current hashes (revert newer patches first) or for
  a live process verifies current memory bytes match the patch before restoring. Live process patches disappear if
  the process exits. Corrupt/partial journal tails are skipped when listing.
- **Live ptrace debugger** — enter a pid (or **Use game**), **Attach** (stops the attached thread; Linux yama
  `ptrace_scope` rules apply), set a software breakpoint address (e.g. selected native function), optionally a
  hardware write watchpoint + length 1/2/4/8, then **Continue** / **Single step** / **Wait** (timeout ms). Stop info
  shows reason (`breakpoint`/`watchpoint`/`single-step`/signal/exited) and registers; **Detach** restores
  breakpoints/watchpoint and resumes. Best-effort single-thread focus; multi-thread games may stop only one thread.
- **Native mod module compile & inject** — write C source (for example an `__attribute__((constructor))` function),
  **Compile .so** (uses system `gcc`/`clang`, shows diagnostics, writes under `.../data/mods/<id>/`), enter target
  pid and **Inject via dlopen**. Injection calls libc `dlopen(path, RTLD_NOW)` in the stopped tracee via ptrace and
  restores registers/trap byte; constructors run in the process. Single-player/offline only; not a general hook
  framework or anti-cheat bypass.
- **PE analysis & patching** — open a PE32+ x86-64 `.exe`/`.dll` (or **Open PE** on a discovered candidate): shows
  image base, entry RVA/VA, sections, imports/IAT, exports, strings and decoded entry instructions. Patches map VA
  to executable raw file offset; backups/journal/revert work like ELF. PE live memory/debug and Wine/Proton
  injection strategy remain M8 hardening (host ELF/ptrace paths only today).

Implementation notes/honesty: the assembly file is mapped via Anvil `MemoryMap`; IL decoding uses Anvil `BinReader`
(226 opcodes from `System.Reflection.Emit.OpCodes`, full operand handling incl. varints/LE floats/switch tables);
metadata tables/signatures are parsed through `System.Reflection.Metadata` (in-box) rather than hand-rolled
ECMA-335 tables. The decompiler handles stack/expression lifting for args/locals/fields/calls/arithmetic/
comparisons/conversions/strings/newobj; branches/loops become `goto IL_xxxx` + labels, missing opcodes marked;
no PDB local names (locals shown as `v0…`), no asynchronous/iterator state-machine recovery, no persistent analysis
cache yet. Roslyn compilation runs in-process in the backend (`Microsoft.CodeAnalysis.CSharp`); patching uses
Mono.Cecil (`MethodBodyPatcher`) to copy the compiled method body and remap types/fields/methods/params/locals/
branches/handlers. Editable scope is limited to non-generic methods on non-generic class/struct types without
abstract/interface members; compiler-generated `<…>k__BackingField` fields are skipped in stubs (properties are not
yet synthesized, so prefer editing methods that reference fields/other methods explicitly). The journal stores
backup pointers + hashes (the backup file holds the original bytes); a crash between DLL rename and journal append
leaves an orphan backup and an unjournaled patched DLL (atomic rename prevents torn files, not that window).
Malformed/truncated/non-managed files return errors without crashing (fuzz tested).

### 8.2 One-click code recipes (“Make a simple mod”, managed + native)

The code explorer also has no-code recipes for changing behaviour:

- **Managed .NET (Unity C#/Mono) methods:** open the game's managed assembly, search for a method (common
  suggestions like `gold`, `money`, `health`, `damage`, `ammo`, `speed`, `IsAlive`, `CanBuy` are one-click search
  chips), click the method, then use **Make a simple mod (no code needed)**. Pick from recipe buttons generated
  from the method's return type: **Always return true/false**, **Return 0/1/custom value**, **Return empty text**,
  **Do nothing (empty method)**, or **Return default**. GameBench writes the C# declaration/body, compiles it with
  Roslyn, saves a backup, and patches only that method; diagnostics appear inline if the method is not editable.
  Restart the game to load the patched DLL; revert from **Patch history** (newer patches first).
- **Native ELF functions:** select a recovered function in the Native ELF workbench and use **Make a simple mod for
  this function**: **Always return true (1)**, **Always return false / 0**, **Return a custom whole number**, or
  **Do nothing (return immediately)**. GameBench assembles the bytes (`mov eax, …; ret`, `xor eax, eax; ret` or
  `ret`), patches the file on disk with an automatic backup, and lists it under **Applied mods for this file** so
  you can revert it in one click. Recipes check the function size so they do not overwrite past a too-small
  function; best for checks/whole-number return values, not floating-point or complex object returns. Restart the
  game after applying/reverting.
- **IL2CPP games such as Megabonk:** use the value mods in §4.0 (Lock value / Watchlist Set) as the no-knowledge
  path. Native recipes remain available if you open `GameAssembly.so` and pick a function yourself; research the
  game single-player/offline only and keep the backup until you confirm the game still works.

## 9. Project status

- **M0 bridge + Vue shell: done** (reusable bridge lives in `../tauri-csharp-bridge/`).
- **M1 memory scanner core: done** — `ProcessSession` (`/proc` discovery/maps + `process_vm_readv/writev` via
  Anvil `DynamicLibrary`), `ScanEngine` (`Anvil.Simd.SimdSpan` pattern search, `MpMcRing` job workers,
  `NativePool` buffers, typed/string/byte-pattern scans, refine predicates, cancel/progress), scanner handlers +
  `ScannerView.vue`, controlled fixture and 13 tests across engine/backend suites.
- **M1.1 release fixes (0.1.2 → 0.1.3):** Tauri `custom-protocol` feature so the release binary embeds the
  frontend (fixes `Could not connect to localhost: Connection refused`); process list now includes
  `/proc/<pid>/cmdline` and auto-refreshes every 5s; early attach memory-access probe + actionable
  yama `ptrace_scope` / `CAP_SYS_PTRACE` errors; installer prints ptrace_scope note.
- **M2 watch/edit/freeze/snapshots/pointer scan: done** — `WatchService` (watchlist edits + undo journal + 50 ms
  freeze loop + saved JSON tables with atomic writes), `ValueCodec`, `SnapshotStore` (GBS1 + CRC32 via Anvil
  `MemoryMap`/`BinReader`/`GrowBuffer`/`SimdSpan.Crc32` + atomic temp replace), `PointerScanner` (Anvil `FlatMap`
  level index + `NativePool` chunk buffers), handlers (`watch.*`, `tables.*`, `scanner.pointerScan`,
  `scanner.snapshot.*`), `WatchlistView.vue` tab + Scanner pointer/snapshot cards, fixture pointer chain, 14
  engine + 7 backend tests = 21.
- **M3 managed decompiler workbench: done** — `ManagedAssembly` (Anvil `MemoryMap` + read-only PE/ECMA-335
  metadata via in-box metadata reader; type/field/method enumeration, signatures + parameter names, search),
  `IlDecoder` (Anvil `BinReader`, 226 opcodes, full operand forms + relative branch/switch targets), operand
  resolution (strings/method/field/type tokens), `CSharpDecompiler` subset (stack lifting to statements, calls,
  fields, arithmetic/comparisons/conversions, labels/goto control flow, unsupported annotations), `FindXrefs`
  intra-assembly callers, `DecompilerService`/`DecompilerHandlers` (`decompiler.load/types/search/type/decompile/
  xrefs/close`), `DecompilerView.vue` tab, compiled `GameBench.DecompilerFixture` corpus + malformed fuzz tests;
  20 engine + 9 backend tests = 29.
- **Release pipeline: done (workflow)** — `.github/workflows/release.yml` on `v*` tags runs tests, builds the
  Tauri release binary + C# backend, packages `gamebench-<version>-linux-x64.tar.gz` + `checksums.txt`,
  publishes the GitHub Release, and verifies `scripts/install.sh` through raw curl/wget one-liners
  (`--downloader curl` / `--downloader wget`), latest resolution, and `--uninstall`. Tag version must match
  `src-tauri/Cargo.toml`, `package.json` and `src-tauri/tauri.conf.json`.
- **M4 managed edit/compile/apply + linking: done** — `GameBench.Compiler` (Roslyn `CSharpMethodCompiler` against
  generated type stub, mapped diagnostics, signature validation; Mono.Cecil `MethodBodyPatcher` with operand/
  symbol remapping), `PatchService` + `DecompilerHandlers` (`decompiler.previewCompile/applyPatch/patches/
  revertPatch`), atomic DLL replace + backup copies + append-only JSONL journal + guarded revert, watch ↔ method
  links (`watch.linkMethod/unlinkMethod`, persisted in tables, `navigation.ts` Watchlist → Decompiler jump),
  Decompiler editor/diagnostics/patch-history/watch-link UI, 2 new backend patch tests + link assertions
  (20 engine + 12 backend = 32 tests, incl. executing patched fixture method in a collectible load context and
  hash-checked revert).
- **M2.1 scanner usability + process picker: done (v0.4.1–v0.5.0)** — `ProcessInfo.Executable` (argv[0]) and
  backend process classification (`kind`: `game`/`launcher`/`process`, `displayName`, `executable`), UI hides
  launcher helpers by default with toggle/hidden count, sorts likely games first, auto-selects visible filter match,
  shows Unity alias; `ScanScope` (`WritableOnly`/`AllReadable`) in `ScanEngine.StartScan`/`scanner.scan`; per-hit
  mapping `region` labels; `scanner.refreshValues` / `ScanEngine.RefreshValues` live numeric re-read with changed
  count; refine history (20 steps) + `scanner.undoRefine`; Scanner UI memory-scope select, region column, Refresh
  values with changed-row highlighting, quick refine buttons, exact-value prefill/tips and Undo refine; 1 new
  engine test + 3 new backend tests (process classification/display name; 21 engine + 15 backend = 36 tests).
  v0.4.3 adds `Max hits` default 50k / `maxResults` + `initialTruncated` fields, prominent capped-scan warning with
  "Set Max hits to 100,000", zero-result checklist with Undo refine/Start new scan, scanned-process identity in the
  Results header and launcher-helper warning. v0.4.4 adds numeric `min..max` inclusive range scanning (`36.5..37.5`,
  any byte offset; refine/refresh compatible), percent syntax (`37%`) and UI percentage-helper one-click scans
  (`int`, `float range`, `double range`, `int×100`), 1 new engine + 1 new backend test (22 engine + 16 backend = 38).
- **Decompiler process discovery + persistent tabs: done (v0.5.1)** — `BinaryDiscovery` (`decompiler.discover`):
  `/proc/<pid>/exe` + `cwd` resolution, game-folder + `*_Data/Managed` + `/proc/<pid>/maps` DLL/EXE/native candidate
  collection, `ManagedAssembly` probing, IL2CPP detection (`GameAssembly.so`/`il2cpp_data`), display names/process
  kind reuse; Decompiler UI **Open from a running game** picker + candidate list with one-click managed Open and
  native/IL2CPP explanation; App tabs kept mounted (`v-show`) with tab-aware polling so process/scan/assembly survive
  tab switches; 2 new backend tests (22 engine + 19 backend = 41).
- **Smart multi-type scan: done (v0.5.0)** — `scanner.multiScan` + `ScanEngine` candidate sessions, labeled progress
  (`kind: "smart"` + `label`), UI Smart scan button generating 3–6 candidate encodings from the displayed value,
  candidate group cards with per-group changed counts/history, Refresh values + quick refine + Undo across all
  groups, focused group selection for table/watch/pointers/snapshot, and zero-candidate guidance; 1 new backend test
  (22 engine + 17 backend = 39 tests).
- **M5 native ELF decompiler-lite: done (v0.6.0)** — `ElfBinary` (Anvil `MemoryMap`; ELF64 x86-64 sections/segments/
  symbols/dynsym/relocations/PLT imports/.rodata strings), `X64Decoder` (hand-written common opcodes + prefixes +
  REX/ModRM/SIB/RIP-relative, unsupported `db` fallback), `NativeBinary` (function discovery from symbols/entry/call
  targets, recursive-descent CFG, call/jump/string/data xrefs + callers, per-binary cache), `NativeLifter`
  (deterministic pseudo-C subset with explicit unsupported comments/counts), backend `native.load/functions/function/
  strings/close` + UI Native ELF workbench (function/string filters, pseudo-C, CFG, xrefs, assembly table),
  discovery **Open ELF**, compiled C `GameBench.NativeFixture`; 4 new engine + 2 new backend tests
  (26 engine + 21 backend = 47). Bridge demo tab removed (bridge still covered by handlers/tests/smoke).
- **M6 native patch/debug/modules: done (v0.7.0)** — `X64Assembler` (patch assembler/labels/trampolines), `PtraceDebugger`/
  `NativeDebugSession` (attach, INT3 breakpoints, single-step/continue/wait timeout, registers, DR0/DR7 hardware
  write watchpoint, remote dlopen injection with OrigRax fix), `NativePatchService` (ELF/PE disk + live process
  patch, backups + `native-journal.jsonl`, hash-guarded revert), `ModService` (gcc/clang compile + inject + list),
  `NativeDebugService`/handlers, UI patch/debug/mod panels; interactive `native_process.c` fixture; 4 new engine
  tests (assembler, breakpoint/step/registers, watchpoint, remote dlopen marker) + 3 new backend tests (ELF
  patch/execute/revert/corrupt journal, live patch + mod compile/inject marker, debugger handler round-trip).
- **M7 PE/Proton analysis + hardening: done (v0.7.0)** — `PeBinary` PE32+ parser (sections/image base/entry/imports
  IAT/exports/strings/entry instruction decode/VA->offset mapping), `PeService` + `pe.load/close`,
  `native.patch.pe.apply/revert`, discovery `isPe` + UI **PE analysis & patching** card + Open PE, copy pseudo-C /
  download report, `docs/PERFORMANCE.md` perf/RSS + security/robustness review; `pe_fixture.c` via clang+lld-link;
  3 new engine tests (assembler, PE parser/mapping/malformed) + 2 new backend tests (PE load/patch/revert/errors)
  → **32 engine + 26 backend = 58 tests**. Live Wine/Proton execution/patching remains M8 hardening.
- **Address labels (`watch.setNotes`):** watchlist rows have inline editable labels (saved in tables; included in `watch.*` responses) and the table load dialog uses a running-process dropdown instead of a raw PID field. (No test-count change; added assertions inside the existing watch workflow test.)
- **Next (M8)**: release hardening/AotSmoke standalone engine, PE live/Proton strategy, persistent caches/hot-load.
