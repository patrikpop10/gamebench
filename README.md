# GameBench (working name)

Local-first game workbench: **process memory scanner + decompiler + patch/recompile** for single-player games.
Design contract: [`docs/SPEC.md`](docs/SPEC.md); usage/runbook: [`docs/USAGE.md`](docs/USAGE.md).

Status right now: **M0–M7 implemented.**
M0: in-process Tauri ⇄ C# bridge + Vue shell. M1: process scanner core (attach/maps/typed/string/pattern scans,
refine, progress/cancel/paging, Scanner UI). M2: watchlist edit/undo/freeze + saved tables + checksummed
snapshot files/diff + pointer-chain scan. M3: **managed .NET decompiler workbench** (read local assembly with
Anvil MemoryMap + ECMA-335 metadata reader, browse types/fields/methods, IL decoder via Anvil `BinReader`,
C-like decompiler subset with IL listing, intra-assembly callers/xrefs, Decompiler tab). M4: **managed edit →
compile → apply** (Roslyn C# method compilation against a generated type stub, Mono.Cecil method-body patching,
atomic DLL replace with backups + append-only patch journal + guarded revert, patch history UI) and **decompiled
↔ live memory links** (link a watched address to a method; saved tables keep the link; jump Watchlist → Decompiler).
Scanner usability: smart multi-type scans with candidate groups, writable-only scans, per-hit region labels, live
Refresh values, quick refine/undo, range/percentage helpers, and a cleaner process picker. Decompiler: Open from a
running game discovers its executable, game folder, mapped DLL/EXE files and Unity `Managed` assemblies automatically
(and flags IL2CPP/native games); tab views stay mounted so switching tabs keeps the attached process, scan results,
and loaded assembly. M5: **native ELF decompiler-lite** — zero-copy ELF64 x86-64 loader (sections/segments/symbols/
imports/relocations/strings), deterministic x86-64 decoder, function + recursive-descent CFG recovery, call/data/
string xrefs, pseudo-C subset lifter with explicit unsupported fallback, assembly listing, strings/functions/imports
workbench, per-binary analysis cache; native ELF candidates discovered from the running game open directly.
M6: **native live patch/debug/modules** — x86-64 byte-patch assembler/trampolines, on-disk ELF patch with
backup/journal/hash-guarded revert, live process-memory patch via ptrace, software breakpoints/single-step/register
view/hardware write watchpoint debugger, C mod module compile + ptrace remote `dlopen` injection. M7: **PE/Proton
analysis + polish** — PE32+ x86-64 parser (sections/image base/entry/imports/exports/strings/entry disassembly),
PE on-disk patch with backups/journal/revert, PE candidates in the running-game picker (`Open PE`), copy/download
function reports, tab-state preservation, and performance/security review notes. M8 (release hardening) remains
planned.

## What is in this repo

| Path | What |
|---|---|
| `docs/SPEC.md` | Product/architecture/milestone contract (M0–M7 implemented, M8 planned) |
| `docs/USAGE.md` | Runbook: app, scanner, watchlist, pointers, snapshots, decompiler, native patch/debug/mod/PE, handlers, packaging, troubleshooting |
| `docs/PERFORMANCE.md` | Indicative local timing/RSS measurements and security/robustness review notes (M7) |
| `src/` | Vue 3 + Vite + TypeScript frontend (Memory scanner / Watchlist / Decompiler tabs; Bridge demo removed) |
| `src-tauri/` | Tauri 2 Rust shell; exposes `dotnet_invoke` and forwards C# events to the webview |
| `src-dotnet/GameBench.Backend/` | C# backend loaded by the Tauri host; scanner/watch/table/snapshot/decompiler/managed+native patch/debug/mod/PE handlers |
| `src-dotnet/GameBench.Engine/` | Anvil-based engine: process/scan/watch support, snapshots, pointers, managed metadata/IL/decompiler, native ELF/PE analysis/lifter, x86-64 assembler, ptrace debugger/injector |
| `src-dotnet/GameBench.Compiler/` | Roslyn C# method compile against an auto-generated type stub + Mono.Cecil method-body patcher |
| `tests/GameBench.Engine.Tests/` + `tests/GameBench.ScanFixture/` + `tests/GameBench.DecompilerFixture/` + `tests/GameBench.NativeFixture/` | Engine tests against controlled child process + compiled C# corpus + compiled C ELF/PE corpora (permission/ptrace fixtures) |
| `tests/GameBench.Backend.Tests/` | Bridge-handler tests (`scanner.*`, `watch.*`, `tables.*`, snapshots, pointers, `decompiler.*`, `native.*`/`mod.*`/`pe.*` incl. patch/debug/revert/journal) |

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

The installer resolves the latest `v*` release (or `--version v0.7.0`), downloads the tarball with curl/wget,
verifies its SHA-256 against `checksums.txt`, installs the binary + backend into
`${XDG_DATA_HOME:-~/.local/share}/gamebench/`, links `~/.local/bin/gamebench`, adds that folder to PATH
(opt out with `--no-path`) and smoke-checks `gamebench --version`.

```bash
curl -fsSL .../install.sh | bash -s -- --version v0.7.0 --no-path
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
| `scanner.processes` | list local Linux processes (`{pid, name, cmdline, executable, displayName, kind}`; `kind` = `game`/`launcher`/`process`) |
| `scanner.attach` | open `/proc/<pid>/maps`; return region/size summary |
| `scanner.scan` | start a scan (`pid`, `valueType`, `value`, `maxResults`, `operationId?`, `scope?` = `WritableOnly`/`AllReadable`) |
| `scanner.refine` | refine a session (`sessionId`, `compare`, optional `value` for exact) |
| `scanner.multiScan` | run several candidate encodings in one operation (`pid`, `candidates: [{label,valueType,value}]`, `scope?`, `maxResults?`, `operationId?`); returns labeled groups with independent sessionIds |
| `scanner.refreshValues` | re-read live numeric values for all hits, update baselines, report `changedCount`/`unreadableCount` |
| `scanner.undoRefine` | restore the hit list/baseline from the previous refine step (up to 20 steps per session) |
| `scanner.page` | page through stored session hits (`sessionId`, `offset`, `limit`) |
| `scanner.cancel` | cancel a running operation (`operationId`) |
| `scanner.release` | drop a scan session (`sessionId`) |
| `scanner.pointerScan` | exact aligned pointer chains to `targetAddress` (`maxDepth`, `maxResults`, `operationId?`) |
| `scanner.snapshot.save` | save current numeric scan hits + live values to a checksummed `.gbs` file (`sessionId`, `label?`) |
| `scanner.snapshot.list` / `diff` / `delete` | list snapshots, diff two (`a`,`b`), delete one (`id`) |
| `watch.list` / `add` / `setValue` / `freeze` / `undo` / `remove` / `clear` | live watchlist with undo journal + freeze loop |
| `watch.linkMethod` / `watch.unlinkMethod` | link a watched address to a decompiled assembly method (stored in watch item + saved tables) |
| `tables.list` / `save` / `load` / `delete` | local saved watchlist tables |
| `decompiler.discover` | inspect a running game (`pid`): executable, game folder, mapped/game-folder DLL/EXE/native candidates, `Managed` folder, managed probes, `il2cppLikely` |
| `decompiler.load` / `close` | open/close a local managed .NET assembly (`path`) -> `assemblyId` + info |
| `decompiler.types` / `search` | paginated/filtered type summaries; search types + methods by name |
| `decompiler.type` | fields + methods of a type (`typeToken`) |
| `decompiler.decompile` | C-like source + IL listing for a method (`methodToken`) |
| `decompiler.xrefs` | intra-assembly callers of a method/field token (`token`) |
| `decompiler.previewCompile` | compile edited C# method declaration with Roslyn; returns success + mapped diagnostics (`assemblyId`, `methodToken`, `source`) |
| `decompiler.applyPatch` | compile + patch method body into the DLL on disk; backup, journal record, reload; returns diagnostics/patch/`restartRequired` |
| `decompiler.patches` | list active/reverted patch records for an assembly (`assemblyId?`) from the journal |
| `decompiler.revertPatch` | restore a patch's backup after hash checks (`patchId`), reloading mapped assemblies |
| `native.load` / `close` | open/close a native ELF64 x86-64 binary (`path`) -> `binaryId` + ELF/analysis metadata |
| `native.functions` | paged/filtered recovered native functions (`binaryId`, `filter?`, `offset?`, `limit?`) |
| `native.function` | pseudo-C, CFG blocks, assembly instructions, calls, xrefs/callers, strings for a native function (`binaryId`, `address`) |
| `native.strings` | paged/filtered printable `.rodata` strings of a native binary (`binaryId`, `filter?`, `offset?`, `limit?`) |
| `native.assemble` | assemble simple x86-64 patch source with labels/relative jumps (`source`, `address?`) -> bytes/error |
| `native.patch.elf.apply` / `revert` | patch on-disk ELF executable bytes at VA with backup + journal; hash-guarded restore (`patchId`) |
| `native.patch.pe.apply` / `revert` | patch on-disk PE32+ executable bytes at VA with backup + journal; hash-guarded restore |
| `native.patch.process.apply` / `revert` | patch live process memory via ptrace (`pid`, `address`, source/bytes) + journaled restore |
| `native.patch.list` | list active/reverted native file/process patches from `patches/native-journal.jsonl` (`path?`) |
| `native.debug.attach` / `detach` | attach a ptrace debug session (`pid`) / detach and resume; returns session id + registers |
| `native.debug.setBreakpoint` / `removeBreakpoint` | software breakpoint (INT3) at `address` |
| `native.debug.setWatchpoint` / `removeWatchpoint` | hardware 1/2/4/8-byte write watchpoint via DR0/DR7 |
| `native.debug.continue` / `step` / `wait` | run/single-step/poll up to `timeoutMs`; returns stop reason, signal, target and registers |
| `native.debug.registers` | read registers for a debug session |
| `mod.compile` / `inject` / `list` | compile C mod to `.so` via gcc/clang (diagnostics), inject via ptrace remote dlopen (`pid`,`path`), list compiled mods |
| `pe.load` / `pe.close` | open/close PE32+ x86-64 binary (`path`) -> `peId` + sections/imports/exports/strings/entry disassembly |

Progress is emitted as the Tauri event `scanner.progress`
(`{ kind, operationId, sessionId, workDone, workTotal, hitCount }`; `kind` = `scan`/`refine`/`refresh`/`pointer`). Value types: `U8/I8/U16/I16/U32/I32/U64/I64/F32/F64`,
`Utf8String`, `Utf16String`, `BytePattern` (hex tokens with `?`/`??`/`*` wildcards). Refine compares: `Exact`,
`Changed`, `Unchanged`, `Increased`, `Decreased` (non-`Exact` requires a numeric scan).

**M2 behavior:** watchlist editing/freezing works on numeric types; edits record an undo journal (latest edit
reverts via `watch.undo`, and undoing also clears freeze on that item); freeze writes the frozen value every ~50 ms
and reports per-item errors. Tables are JSON under `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/tables/`;
snapshots are binary `GBS1` files with CRC32 validation under `.../snapshots/` (atomic temp-file replace on save).
Snapshots/diff require a numeric scan session and read the live value of each hit at save time. Pointer scan checks
8-byte aligned words in writable readable regions (depth 1–8, maxResults ≤ 500, cancellable; progress kind `pointer`).

**M2.1 scanner usability (v0.4.1–v0.5.0):** `scanner.scan` accepts `scope` (`WritableOnly` default in the UI for mutable
values; `AllReadable` for read-only strings/patterns) and every hit carries a `region` label from `/proc/<pid>/maps`.
`scanner.refreshValues` re-reads live values for numeric hits, updates their stored baseline, and reports
`changedCount`/`unreadableCount`; the UI highlights changed rows and feeds directly into a Changed/Increased/Decreased
refine. `scanner.refine` records up to 20 history steps and `scanner.undoRefine` restores the previous hit list/baseline
and exact value. The UI adds quick refine buttons (Changed/Unchanged/Increased/Decreased), exact-value prefilling, and
step-by-step guidance. **Smart scan (multi-type) + percent/range scans:** numeric scans accept `min..max` inclusive ranges
(e.g. `0.365..0.375`, `36..38`) and percent syntax (`37%` → int `37` or float `0.37`). **Smart scan** enters the
displayed value once (e.g. `35` or `37%`) and scans all plausible encodings at once — raw int/float/double plus
percentage int/float-range/double-range/scaled-int — returning candidate groups. **Refresh values** refreshes every
group and highlights those with changed counts; quick refine buttons (`Changed`, `Increased`, …) apply across all
groups, so the real storage type/representation reveals itself without guessing. Focused group cards switch the
results table, watch/pointer/snapshot actions, and full per-group refine/undo; a percentage helper also still offers
one-click single-candidate scans. `Max hits` defaults to 50,000 (cap 100,000); responses expose `maxResults`/`initialTruncated`,
and the results panel warns prominently when the initial scan was capped (the usual reason an Increase/Changed refine
returns 0 for a common value like gold=35) with a one-click path to undo, raise the cap, and re-scan. Zero-result
refines show a checklist (truncated candidate list, wrong launcher process, wrong numeric type, reloaded save).
Process discovery now resolves argv[0] (`executable`), gives a friendlier `displayName`
(Unity's comm `Unity Main Thre` displays as `Go Next.x86_64`), classifies Steam/Proton wrapper processes as
`launcher` (`reaper`, `srt-bwrap`, `pv-adverb`, `steam-runtime-*`, shell wrappers) versus likely `game`
(`/steamapps/common/` paths, Unity processes), hides launcher helpers by default with a toggle, and auto-selects the
first visible match when filtering. Refresh/undo physically read/restore scan state only; they never write game
memory.

**Decompiler process discovery + persistent tabs (v0.5.1):** the Decompiler tab's **Open from a running game** picker
lists processes (likely games first, launcher helpers hidden), calls `decompiler.discover`, and shows the process
executable, game folder, mapped/game-folder DLL/EXE + native runtime files, and `*_Data/Managed/*.dll` candidates with
a managed-probe chip. Managed candidates open with one click; native files are listed with the IL2CPP/native notice
(Go Next is IL2CPP: `GameAssembly.so` + `il2cpp_data`, no managed DLLs; native ELF decompilation is M5). Tab views use
`v-show` instead of unmounting, so switching tabs preserves the attached process, scan results, watchlist/selected
rows and loaded assembly. Tests: 2 new backend discovery tests (current-process discovery + managed/IL2CPP candidate
collection); 22 engine + 19 backend = 41.

**M5 native ELF decompiler-lite (v0.6.0):** the Decompiler tab also has a **Native ELF workbench**: open a Linux
x86-64 executable/`.so` manually or click **Open ELF** on a discovered native candidate (including Go Next's
`GameAssembly.so`/executable). It shows ELF metadata/imports, searchable recovered functions, a pseudo-C subset,
CFG blocks, calls/strings/xrefs/callers, an assembly instruction table with explicit unsupported annotations, and
filterable `.rodata` strings. Deterministic; unsupported instructions are never silently guessed. 4 new engine tests
(ELF metadata/imports/strings, decoder ops/fuzz fallback, function/CFG/xref/pseudo-C corpus, malformed/wrong-arch)
+ 2 new backend handler tests (`native.*` round-trip/errors) → **26 engine + 21 backend = 47 tests**. The Bridge demo
tab was removed (the bridge remains exercised by backend handlers/tests and the sibling bridge smoke).

**M6 native patch/debug/modules (v0.7.0):** Native workbench exposes a **Native patch & journal** card (simple
x86-64 assembler + raw hex, target opened ELF/PE on disk with backups/journal/hash-guarded revert or live process
memory via ptrace), a **Live ptrace debugger** card (software breakpoints, single-step, registers, hardware write
watchpoints, detach), and **Native mod module compile & inject** (gcc/clang `-shared -fPIC` to local data dir,
diagnostics, ptrace remote `dlopen` injection in a stopped single-thread target). Patch journal is
`.../patches/native-journal.jsonl` with corrupt-tail skipping. Native **copy pseudo-C / download report** actions
are in the function detail pane. Module compilation at runtime requires gcc/clang; tests compile C fixtures with
gcc/clang and PE fixtures with clang+lld-link.

**M7 PE/Proton analysis + polish (v0.7.0):** PE32+ x86-64 parser (`PeBinary`) shows sections/image base/entry RVA+VA/
imports with IAT/exports/strings and decodes entry-point instructions; running-game discovery flags PE candidates
(`Open PE`); on-disk PE patch uses VA->executable raw offset mapping with the same backup/journal/revert rules.
Live game processes under Wine/Proton remain limited to host ptrace/ELF/memory paths already supported; PE live
patching/hooking strategy is documented as future hardening. See `docs/PERFORMANCE.md` for indicative timings/RSS and
security/robustness notes. Tests: 32 engine + 26 backend = 58.

## Tests / checks

```bash
dotnet build GameBench.slnx
dotnet test GameBench.slnx             # 32 engine tests + 26 backend handler tests = 58 (needs gcc/clang + lld-link for fixtures)
npm run build                          # vue-tsc + vite build
cargo check --manifest-path src-tauri/Cargo.toml
bash ../tauri-csharp-bridge/scripts/smoke.sh
```

Engine tests cover the scanner/watch/freeze/snapshot/pointer fixture (real child process `GameBench.ScanFixture`)
including writable-only scope, live value refresh and refine undo, plus a compiled C# assembly corpus
(`GameBench.DecompilerFixture`): IL decoder, metadata enumeration/search, pseudo-C# decompilation (straight-line +
goto/label branch/loop), intra-assembly xrefs, malformed-assembly fuzz.

**M3 decompiler behavior & limits:** assembly files are mapped read-only with Anvil `MemoryMap`; PE/CLI
metadata + ECMA-335 tables/signatures are read via the in-box `System.Reflection.Metadata` reader (pragmatic
choice over hand-rolling 45 tables; Anvil handles mapping and IL decoding via `IlDecoder`/`BinReader`); IL
disassembly covers all 226 `OpCodes` with resolved tokens/strings/branch targets; decompilation is a subset
(straight-line getters/setters/arithmetic/field access/calls produce plain assignments/returns; branches/loops
emit labels + `goto IL_xxxx`; array/string-interpolation lowering and rare opcodes are annotated as approximated).
Xrefs are intra-assembly MethodDef-token matches; no persistent analysis cache or PDB local names yet (locals are
`v0…`, parameters use metadata names). **M5 native ELF:** `ElfBinary` maps the file via Anvil `MemoryMap` and parses
ELF64 x86-64 headers/sections/segments/symbols/dynsym/relocations/PLT imports/`.rodata` strings; `X64Decoder` is a
hand-written decoder subset; `NativeBinary` recovers functions from symbols/entry/call targets and CFG blocks by
recursive descent, collects call/jump/string/data xrefs and callers, and caches per-binary analysis; `NativeLifter`
emits deterministic pseudo-C (`local_*`, ABI `argN`, calls, compares/branches, arithmetic, `goto` labels) with
explicit `// unsupported:` comments + counts and full annotated assembly listing. Unsupported/unknown opcodes fall
back to `db` rows rather than guessing; no persistent disk analysis cache yet; native live patching is M6.

**M4 edit/patch behavior & limits:** `DecompilerView` offers **Edit & compile** on a selected method (pre-filled
with a valid C# method template), **Preview compile** diagnostics mapped to the user snippet, and **Apply patch to
DLL**. Compilation runs in-process with Roslyn (`Microsoft.CodeAnalysis.CSharp`) against an auto-generated stub of
the declaring type (fields/method signatures/params); the compiled method body is copied into the target method by
`MethodBodyPatcher` (Mono.Cecil) with type/field/method/parameter/local/branch/exception-handler remapping. Before
writing, the original DLL is copied to `${GAMEBENCH_DATA_DIR:-~/.local/share/gamebench/data}/patches/backups/`;
the new image is written via temp file + rename, then an append-only JSONL record (`patches/journal.jsonl`) is
appended with SHA-256 hashes of original/patched bytes. Revert verifies the backup hash and refuses if the DLL was
modified by a newer patch, then restores the original image and reloads open Decompiler mappings. A running game
keeps already-loaded code in memory, so **restart the game** after patching. Only non-generic class/struct methods
(no abstract/interface members, no nested/generic types) are editable so far; source edits recompile **one method
body**, not the whole assembly. **Decompiled ↔ live memory links:** link a watch item to the current method
(`watch.linkMethod`, stored in tables) and use **Open in Decompiler** in the Watchlist tab to jump back to the
method. The patch journal stores backup paths/hashes/notes (not raw old/new byte arrays in the JSONL), and the
crash window between atomic DLL replace and journal append is documented in `docs/SPEC.md` §13.
