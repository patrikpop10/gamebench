# GameBench — local game workbench (SPEC)

Status: **M0–M7 implemented.** Bridge + Vue shell (M0), scanner (M1), watch/snapshots/pointers (M2), managed
decompiler (M3), managed edit/compile/apply + live links (M4), native ELF decompiler-lite (M5), native live
patch/debug/modules (M6), and PE/Proton analysis + polish (M7) are built; M8 release hardening remains planned.
Reusable bridge: [`../tauri-csharp-bridge/`](../tauri-csharp-bridge/README.md); implementation notes: §10 (M1),
§11 (M2), §12 (M3), §13 (M4), §14 (M5), §15 (M6), §16 (M7).

Working name: **GameBench** (placeholder; rename before any public release).

---

## 1. What it is

A **local, Linux-first desktop workbench for single-player game modding and reverse engineering** that unifies:

1. **Live process memory scanner** — inspect, search, watch, freeze, edit and snapshot a running game's memory.
2. **Decompiler / binary explorer** — read game binaries/assemblies, recover functions, control flow, cross
   references and C-like pseudocode, with an interactive UI.
3. **Edit / patch / recompile** — change behaviour and load the change back into the game, with backups and undo.

The user interface is a Tauri 2 desktop app (**Vue 3 + TypeScript** frontend) with a **C# backend** hosted
in-process. The systems engines are built on **Anvil** (`AnvilSharp.Toolkit`) so zero-GC/SIMD/mmap/native-interop
machinery is used where it actually matters (memory scanning, binary parsing, analysis caches, patch pipelines).

### 1.1 Two target modes (round-trip honesty)

| Mode | Game class | Decompile | Edit → recompile | Memory tools |
|---|---|---|---|---|
| **A. Managed** | C#/.NET/Mono games, Unity **Mono** (not IL2CPP), FNA/MonoGame, Windows games under Proton | ECMA-335 metadata + IL → C# | **Full round-trip:** edit source/IL → compile against game refs → replace DLL (backup) → restart / hot-load | Full scanner, typed/static-field awareness where runtime metadata allows |
| **B. Native** | Linux ELF x86-64, Proton/Wine PE x86-64 | Disassembler → CFG/IR → pseudo-C (subset; fallback annotated asm) | **Not whole-program recompilation.** Patch bytes/instructions in place, or compile a small native mod module (C/C++) and inject/hook it | Full scanner; patch sites / breakpoints linked to decompiled blocks |

**Non-negotiable honesty:** decompiled native pseudocode is *analysis output*, not buildable source. Only
managed/bytecode targets support true edit → recompile → load. The UI must never suggest otherwise.

### 1.2 Principles

- **Purely local.** No cloud, no accounts, no telemetry, no remote services. Games are opened from local paths;
  process attachment is local. No hardware-specific features (no GPU/SDK/console/anti-cheat dependencies).
- **Single-player / offline only.** Online games and anti-cheat are explicitly out of scope; operations must be
  safe-and-reversible for the user's own local binaries/processes.
- **Interactive first.** Every engine must be usable live from the UI: scan results update, decompiled views link
  to addresses/patches, events stream from C# to Vue.
- **Reversible and explicit.** All disk modifications are backed up and journaled; memory writes are explicit,
  user-confirmed, and recorded; never silently modify files or processes.
- **Bench-friendly.** Each engine is a standalone library/service with a headless CLI/test harness; the UI is a
  thin client of the backend contract.

### 1.3 Non-goals

- Full Ghidra/IDA/Binary Ninja parity (C++ templates, RTTI/vtables, exception unwinding, indirect jump recovery,
  SIMD instruction semantics, full type inference).
- Multiplayer/online cheat tools or anti-cheat bypass.
- Kernel drivers/modules, game-engine-specific plugin ecosystems, console/emulator cards, cloud sync.
- Windows/macOS UI parity in v1 (Linux/Hyprland first; PE/Proton handling is in-scope for game binaries, but host
  UI targets Linux first).
- Serving the UI over HTTP or spawning a second backend process for M0.

---

## 2. Core workflows

### 2.1 Managed game (Mode A)

1. **Open game** — choose game directory / assembly (e.g. `Managed/Assembly-CSharp.dll`), detect references and
   runtime (Mono / .NET), create a GameBench project.
2. **Explore** — assembly tree (namespaces/types/methods/fields), decompiled C# pane, IL pane, xrefs/search.
3. **Edit** — change C# in the editor, compile with Roslyn (in a helper or in-process compiler service) against
   the game's own reference assemblies; show compile diagnostics.
4. **Apply** — replace the DLL with automatic backup/journal, or hot-load via runtime hook/restart. Revert at any time.
5. **Attach** — attach to the running game with the memory scanner; scan values/patterns, watch/freeze/edit,
   snapshot/diff, inspect static fields/objects where runtime metadata is available.
6. **Link** — decompiled methods/types ↔ live objects/fields ↔ scan addresses/pointer chains where possible.
7. **Iterate** — recompile/patch again; verify in game; keep notes/bookmarks in the project.

### 2.2 Native game (Mode B)

1. **Open binary** (ELF; later PE/Proton/Wine) — analyze sections, symbols, imports, strings, relocations.
2. **Analyze** — disassemble (own x86-64 decoder or optional Capstone via `DynamicLibrary`), recover functions,
   CFG, call graph, xrefs; lift to IR, simplify, emit C-like pseudocode for common patterns; fallback annotated asm.
3. **Attach** — same memory scanner as Mode A; live scan/edit/freeze; pointer scan; snapshots.
4. **Debug / patch** — breakpoints/single-step/registers/watchpoints; live byte patches (assembler/trampoline) or
   compile a small native C/C++ mod module and inject/hook it (`LD_PRELOAD` for native ELF; PE-side hooking for
   Proton is later). Everything journaled and revertible.
5. **Verify** — inspect memory/registers after patch; record notes and patch history in the project.

---

## 3. Architecture

```
Vue 3 + Vite + TypeScript (src/)
        │  window.__TAURI__.core.invoke('dotnet_invoke', { method, params })
        │  listen('<event>', handler)
        ▼
Tauri 2 Rust shell (src-tauri/)
        │  tauri-csharp-bridge crate (../tauri-csharp-bridge/rust/)
        │  hostfxr → CoreCLR in-process → [UnmanagedCallersOnly] entry points
        ▼
C# backend (src-dotnet/)
   ├─ TauriCSharpBridge   — JSON method router, emit callback, FFI entry helper (../tauri-csharp-bridge/dotnet/)
   └─ GameBench.Backend   — BridgeEntry + registered handlers
        │
        ▼ (future, unparked milestones)
Anvil-based engines: ProcessSession / ScanEngine / Decompiler / PatchService / ProjectStore
```

### 3.1 M0 bridge contract (implemented)

- **No HTTP/localhost server.** The `.NET` runtime is loaded in-process through `hostfxr` (`netcorehost` crate).
  The backend is a normal class library (`GameBench.Backend.dll`) with `[UnmanagedCallersOnly]` exports:
  - `Invoke(byte* requestUtf8, int len, int* outLen) -> byte*` — returns a UTF-8 JSON response allocated with
    `Marshal.AllocHGlobal`; Rust copies it and calls `Free(byte*)`.
  - `Free(byte*)` — frees a response buffer.
  - `RegisterEmit(IntPtr callback)` — Rust registers an `extern "C"` callback; C# calls it to emit events.
- **Request JSON** (Rust → C#): `{ "method": "<name>", "params": <optional JSON value> }`
- **Response JSON** (C# → Rust): `{ "ok": true, "data": <JSON value|undefined> }` or
  `{ "ok": false, "error": "<message>" }`
- **Tauri command:** `dotnet_invoke(method, params) -> Result<serde_json::Value, String>` (runs on a blocking thread
  pool so long scans do not stall the webview). Frontend helper: `call<T>(method, params)`.
- **Events:** C# `BridgeRuntime.Emit(name, jsonNode)` → Rust callback → `app.emit(name, parsedJson)`. Frontend
  helper: `onEvent<T>(name, handler)`.
- **Backend loading path:** dev `src-tauri/target/debug/dotnet/` (written by the C# build via `OutputPath`),
  bundle `dotnet/` resource; override with env `GAMEBENCH_DOTNET_DIR`.
- **Adding commands:** register handlers manually in `BackendHandlers.CreateRouter()` — no reflection/DI required
  (keeps it AOT/trim-friendly and fast); params/results are `JsonNode`.
- **Threading:** invoke may be called concurrently from Rust worker threads; handlers must be thread-safe. Long
  operations return quickly or emit progress events; cancellation is via a future handler convention
  (`*.cancel` with op id) to be designed in M1.

### 3.2 Planned engines (to be built after unparking)

| Engine | Responsibility | Anvil ownership |
|---|---|---|
| `ProcessSession` | Process discovery/attach, `/proc/<pid>/maps`, region read/write (`process_vm_readv/writev`), ptrace attach/permissions | Native interop (`DynamicLibrary`/libc/P/Invoke), `NativePool`/`Arena` buffers, `GuardRegionAllocator` for safe copy windows |
| `ScanEngine` | Value/pattern scans, refine predicates, snapshots/diffs, freeze/edit loop, pointer chains, saved tables | SIMD kernels + `Isa` fallback, `MpMcRing`/`SpscRing` worker→UI, `FlatMap` address/result state, `MemoryMap` snapshot files, `Slab`/`Arena` |
| `BinaryStore` | Map binaries/assemblies/ROMs read-only zero-copy; analysis cache persistence | `MemoryMap`, `BinReader`/`BinWriter`/`[NativeStruct]`, `SimdSpan.Crc32` |
| `Decompiler` | Managed: metadata/IL parsing, IL→C# structuring; Native: loader, disassembler, CFG/xrefs, IR/SSA, pseudo-C | `BinReader`/`BinWriter`, `FlatMap` symbols/types/xrefs, `Slab` IR nodes, `Arena` per-function, worker rings, SIMD pattern/string/xref scanning |
| `PatchService` | Managed: Roslyn compile helper + DLL replace/hot-load; Native: assembler/trampoline byte patches + mod module compile/inject | `BinWriter` patch/IR records, `MemoryMap` patch journal + CRC, native interop (clang/Capstone/`ptrace`), `DynamicLibrary` |
| `ProjectStore` | Per-game project: paths, backups, notes, saved scans, analysis cache, patch journal | `MemoryMap` segments, `[NativeStruct]` headers, `BinReader/BinWriter`, CRC recovery |
| `Bridge` (M0) | UI ↔ backend JSON router/events | separate from engines; no engine code in M0 |

---

## 4. Memory scanner engine (first implementation target)

### 4.1 Capabilities

- **Processes:** list processes (`/proc`), attach by PID or name, auto-attach rules per project; map regions with
  permissions (`r`, `w`, `x`, private/shared) from `/proc/<pid>/maps`; handle `ptrace_scope`/permission errors with
  clear messages and optional helper hints.
- **First scan:** exact typed value (`u8/u16/u32/u64/i8/i16/i32/i64/f32/f64`), UTF-8/UTF-16/ASCII string, byte
  pattern (with wildcards), range; scan all readable regions or user-selected regions.
- **Refine:** exact new value, changed, unchanged, increased, decreased, within range, bitwise predicates.
- **Results:** compact address list + previous value/type; sortable/filterable; live view with addresses grouping;
  select/watch; re-read values.
- **Watch/freeze/edit:** pin addresses; poll/freeze with configurable interval; write values/bytes with
  confirmation; restore original; audit log of every write; ignore non-writable addresses.
- **Snapshots/diff:** save full scan snapshots to disk (mmap-backed) and compare two snapshots (changed/added/
  removed regions/values) without re-attaching.
- **Saved tables:** per-game tables with notes/types/groups; auto-reattach by process name; export/import.
- **Pointer scan (M2):** pointer-chain search for a target address (depth/range limits), save/resolve chains,
  re-evaluate after restart.
- **Struct overlays (later):** define typed layouts at an address and bind fields to decompiler-derived offsets.
- **Safety:** read-only by default; writes only with explicit user action; track original bytes per address;
  never touch kernel memory; bounded scan budgets and cancellation.

### 4.2 Performance/architecture requirements

- Scan speed target: **multi-GB/s** on mapped private regions for 32/64-bit aligned scans using AVX2 kernels
  (differential-tested against scalar); automatic scalar fallback from `Anvil.Interop.Isa`; no managed
  per-address allocations while scanning.
- Worker model: one or more scan threads partition regions → results into native arrays → `MpMcRing`/`SpscRing`
  → UI snapshot; cancellation checked every chunk; progress events throttled (e.g. ≤ 20 Hz).
- Values read/written via `process_vm_readv`/`process_vm_writev` (or `/proc/<pid>/mem`) in page-sized chunks
  into `NativePool` leases; partial-read handling for unmapped races; protection/permission errors per region.
- Freeze loop: single low-overhead timer thread; writes only changed values; per-address failure detection and
  UI notification; optional stop on exit/detach.
- Tests: a controlled helper target process with known memory patterns (values, changing values, strings, regions);
  SIMD-vs-scalar differential fuzz; snapshot round-trip + crash (kill -9) recovery; malformed `/proc` input fuzz.

### 4.3 UI surface

- Dedicated Scanner view: process picker/attach bar, scan input (type/value/scope), refine action bar, results
  table (virtualized), watch list, freeze/edit controls, snapshots panel, saved table sidebar.
- Status/events bar showing attach state, permissions, scan progress, active freezes.
- Linkable to decompiler/patch views via a shared address/selection model (M4/M6).

---

## 5. Decompiler / patch engine requirements

### 5.1 Managed (Mode A) — first-class round-trip

- **Metadata/IL reader:** parse ECMA-335 (PE/CLI metadata tables, heaps, generic signatures, custom attributes,
  PDB symbols if present) with Anvil `BinReader`/`[NativeStruct]`; mmap the assembly file.
- **Decompiler:** IL → C# AST for common patterns: sequential statements, assignments, arithmetic/bit ops, calls,
  fields, arrays, `if/else`, `switch`, loops, basic `try/catch`, string/primitive literals; fallbacks emit
  structured IL comments instead of wrong C#. Track confidence/coverage per method.
- **Compile/apply:** edited C# / IL → assembly via Roslyn (helper process or in-process with compatible runtime),
  referencing game's own DLLs; diagnostics shown in UI; replace DLL with backup + journal; optional hot-reload via
  runtime hook (BepInEx/Mono debugging) only if reliable; otherwise restart prompt.
- **Limits:** async/iterator/state-machine lowering, pattern matching, expression trees, dynamic features, C++/IL2CPP
  not covered in first milestones (explicitly flagged in UI).

### 5.2 Native (Mode B) — analysis + patch/hook

- **Loader:** ELF x86-64 first (sections, segments, symbols, dynamic imports, relocations, strings); PE/Proton later.
- **Disassembler:** own x86-64 decoder tables (or optional Capstone via `DynamicLibrary`); decode to internal
  instruction/operand model; linear sweep + recursive descent boundary recovery; function/CFG/call graph; xrefs.
- **Lifter/IR:** load/store/arithmetic/call/branch/compare operations → SSA-ish IR; simplify; emit pseudo-C for
  supported ops; fallback pseudo-asm with annotations rather than pretending.
- **Live view:** address ↔ block mapping for xrefs, breakpoints, watchpoints, register/stack/hex views; link patches
  to decompiled blocks.
- **Patching:** byte-level assemble/patch (in-memory process or copy-on-disk with backup) + trampolines/code caves;
  compile small native mod modules (C/C++ via clang helper) and inject (LD_PRELOAD / ptrace for ELF; PE hooking
  later for Proton); patch journal + revert.
- **Scope discipline:** no whole-program "recompile" claims; decompiler coverage and unsupported constructs are
  surfaced honestly.

---

## 6. Persistence formats

All binary formats are little-endian, versioned, with explicit sizes and CRC32 (`SimdSpan.Crc32`) where recovery matters.

- **Bridge request/response:** JSON as in §3.1 (human-debuggable; no binary FFI ABI beyond the 4 entry points).
- **Project file:** per-game directory under app data or chosen project path: `project.json` (game paths, mode,
  settings), `backups/`, `patches/` (journal entries + original/new bytes/files), `tables/` (saved scans),
  `cache/` (analysis cache and scan snapshots), `notes/`.
- **Analysis cache segments:** magic `GBC1`, version, record type, lengths, payload, CRC32; records for
  functions/blocks/xrefs/strings/type hints; append-only with periodic compaction; mmap read for queries.
- **Scan snapshot:** magic `GBS1`, version, process identity (pid/exe hash), region table, typed value columns;
  mmap-backed random access; CRC per chunk; safe to delete/recreate.
- **Patch journal:** append-only records `{timestamp, file/process, target, old bytes, new bytes, reason, op id}`;
  replay/verify for revert; CRC; survives crash (partial tail detected and ignored).
- **Bridge events:** JSON payload per event name; event names are strings (documented in UI/backend registry).

---

## 7. Milestones

| Milestone | Deliverable | Gate |
|---|---|---|
| **M0 — Bridge + Vue shell** ✅ | Tauri 2 + Vue 3 app; in-process C# host via hostfxr; `dotnet_invoke`, C#→Rust events, handler registry; smoke example; Vue demo UI; this SPEC | Headless bridge smoke passes (`app.ping`, `app.echo`, error path, `demo.tick` event); `dotnet build GameBench.slnx`; `npm run build`; `cargo check`; app launches in dev |
| **M1 — Process session + scan core** ✅ | Process picker/attach, maps parser, typed/pattern scans, refine predicates, results table, cancellation/progress; Scanner view in UI | Controlled target-process fixture; SIMD-vs-scalar differential tests; end-to-end invoke from Vue — **met** with fixture tests (10 engine + 3 backend), hostfxr probe (`scanner.processes/attach/scan/refine/release`), Vue Scanner view build; §10 |
| **M2 — Watch/freeze/snapshots/pointer scan** ✅ | Watchlist, freeze/edit with undo, snapshots + diff, saved tables, pointer-chain scan | Persistence round-trip + kill recovery; permission-failure UX; no GC hot-path leaks — **met**: 4 new engine tests (ValueCodec, pointer chain, GBS1 snapshot save/load/diff/corruption) + 4 new backend handler tests (watch/freeze/undo/remove, tables round-trip, snapshot diff, pointer scan), atomic temp-replace writes/CRC; §11 |
| **M3 — Managed decompiler (metadata/IL)** ✅ | ECMA-335 reader, IL disassembly, C# decompilation for common patterns, assembly tree/search/xrefs, analysis cache | Corpus of compiled C# methods with normalized expectations; malformed assembly fuzz; viewer UI — **met except persistent analysis cache (deferred)**: 6 managed tests (IL decoder, metadata/search, straight-line decompile, branch/loop labels, xrefs, malformed fuzz), 2 backend handler tests (`decompiler.*`), Decompiler UI tab; metadata tables via in-box `System.Reflection.Metadata` over Anvil `MemoryMap`, IL decode via Anvil `BinReader`; §12 |
| **M4 — Managed edit/compile/apply + linking** ✅ | In-app edit, Roslyn compile helper + diagnostics, DLL replace/backup/journal, restart/hot-load path; decompiled ↔ live memory links | End-to-end modify a sample C# game/test assembly, load, verify in memory; backup/revert tests — **met**: Roslyn compile preview + mapped diagnostics, Mono.Cecil method-body patch, atomic DLL replace, backup copy + JSONL journal + hash-guarded revert, patched fixture method executed in a collectible load context, original hash restored on revert, watch ↔ method links persisted in tables; restart-required semantics (no hot-load yet); §13 |
| **M5 — Native ELF decompiler-lite** ✅ | ELF loader, x86-64 decoder, CFG/function recovery, xrefs/strings, IR + pseudo-C for common ops with asm fallback; analysis cache | Corpus of compiled C snippets; deterministic analysis; graceful unsupported-op fallback — **met**: `ElfBinary` + `X64Decoder` + `NativeBinary` + `NativeLifter`, compiled C fixture corpus with structural assertions, malformed/wrong-arch rejection, decoder random-byte fuzz, explicit unsupported `db`/comment fallback; per-loaded-binary analysis cache (persistent GBC1 cache deferred); native workbench UI + Open ELF; §14 |
| **M6 — Native live patch/debug + mod modules** ✅ | Breakpoints/step/registers/watchpoints, byte patch assembler/trampolines, patch journal/revert; native mod module compile/inject (ELF) | Patch/verify/revert on fixture binaries/processes; crash-recovery of journal; updated demo game test — **met**: `X64Assembler`, `PtraceDebugger`/`NativeDebugSession`, ELF/process patch + backup/journal/hash-guarded revert, mod compile + inject; interactive `native_process` fixture executes patched functions, live patch/revert + corrupt journal tail + debugger handler round-trip tests; §15 |
| **M7 — Proton/PE + polish** ✅ | PE/Wine/Proton support (analysis + memory + patch strategy), rich UI linking/notes/export, performance/hardening | Proton fixture; full e2e; perf/RSS budgets; security/robustness review — **met for PE fixture/analysis/patch + UI polish**: `PeBinary` + `pe_fixture.c`, PE disk patch/revert with backups/journal, discovery Open PE + PE card, copy/download reports, `docs/PERFORMANCE.md`; live Wine/Proton execution/injection remains M8 hardening; §16 |
| **M8 — Release hardening** | Packaging, installer, docs/user guide, CI, AotSmoke for standalone engine binaries, permissions guidance | Package launch test; all gates green; known limits documented |

Engine building order is **M0–M7 done → M8 hardening**.
(One mode can start earlier in parallel if the scanner core is extracted as a standalone library first.)

---

## 8. Testing & quality gates

- **Bridge:** headless `../tauri-csharp-bridge/rust` smoke example; Rust unit tests for JSON/error paths; C# router
  tests; no panics across FFI; invalid JSON/UTF-8 handled; memory ownership/free verified (stress repeats).
- **Memory scanner:** deterministic helper target process; differential SIMD vs scalar fuzz across alignment/type/
  boundary cases; snapshot round-trip/crash recovery; permission-denied paths; leak canary on native pools.
- **Decompiler:** compiled-source corpus (C#/C) with structural assertions; malformed binary fuzz; coverage report;
  fallback never silently wrong; cache corruption recovery tests.
- **Patch/recompile:** backup/revert round-trip; kill during apply; journal replay; end-to-end on fixture game/
  assembly; original file hash restored on revert.
- **UI:** Vue typecheck/build; component tests for scanner controls; manual Hyprland smoke; Tauri dev launch check.
- **Performance:** scan throughput and memory budgets recorded in docs; no per-address GC allocation in scan path.

---

## 9. Risks, limits & open questions

- **Native decompilation is research-grade.** Mitigate with explicit subset, confidence/fallback, and staged
  milestones; never market round-trip recompilation for native binaries.
- **IL2CPP/Unity modern games** are native and lack clean managed recompile; Mode B support only.
- **Proton/Wine** adds PE/hooking complexity; initial supported native host is Linux ELF; PE analysis can come first.
- **Permissions:** attaching requires same-user ptrace or `CAP_SYS_PTRACE` / `ptrace_scope` adjustments; UI must
  explain and never escalate silently.
- **Roslyn in the bridge process:** M4 runs Roslyn in-process in the backend (no helper JIT process yet; keep
  compile calls serialized/isolated from scanning hot paths). A helper process remains a future hardening option if
  compilation pressure or dependency conflicts appear.
- **Anti-cheat/online games** unsupported; tool should refuse/warn for protected processes where detectable and
  document the single-player/offline boundary.
- **Name & branding:** `GameBench` is a placeholder.
- **Next step:** M8 release hardening (AotSmoke standalone engine helpers, packaging/CI checks, live Wine/Proton
  strategy, persistent caches/hot-load, known-limits docs).

---

---

## 10. M1 implementation notes (done)

**Shipped**

- `src-dotnet/GameBench.Engine/` (AnvilSharp.Toolkit 0.1.3):
  - `ProcessSession`: `/proc` process discovery, `/proc/<pid>/maps` parsing (start/end/perms/offset/path),
    `process_vm_readv`/`process_vm_writev` via `Anvil.Interop.DynamicLibrary` (`libc.so.6`; includes the
    6-argument flags=0 ABI of glibc 2.44), partial-read handling, `TryReadMemory`/`ReadMemory`/
    `TryWriteMemory`/`WriteMemory`, `ProcessSummary` counts.
  - `ScanEngine`: `ParsedQuery` for `U8/I8/U16/I16/U32/I32/U64/I64/F32/F64`, `Utf8String`, `Utf16String`,
    `BytePattern` (hex tokens + `?`/`??`/`*` wildcards); initial scan splits readable regions into 4 MiB
    chunks with pattern-length overlap, distributes `ChunkJob`s through `Anvil.Collections.MpMcRing`, workers
    lease buffers from per-worker `Anvil.Memory.NativePool`, pattern search uses `Anvil.Simd.SimdSpan.IndexOf`;
    progress via timer/Interlocked counters with throttled callbacks; cancellation token checked per chunk/match;
    result cap (`maxResults`) with `truncated` flag; worker results sorted by address.
  - Refine: `Exact` re-parses the target value (numeric/string/pattern), `Changed`/`Unchanged`/`Increased`/
    `Decreased` compare current value against each hit's stored value for numeric types; per-hit reads reuse
    scratch buffer; optional `regionFilter` for scoped engine scans.
  - Models: `ScanValueType`, `ScanCompare`, `ScanHit(Address, RawValue)`, `ScanProgress`, `ScanSessionState`
    with `SyncRoot`, `Hits`, `Truncated`, `MaxResults`.
- Backend bridge handlers (`ScannerHandlers.cs` + `ScannerService.cs`):
  `scanner.processes`, `scanner.attach`, `scanner.scan`, `scanner.refine`, `scanner.page`, `scanner.cancel`,
  `scanner.release`; session/operation dictionaries; `operationId` cancel support; `scanner.progress` events
  (`kind`, `operationId`, `sessionId`, `workDone`, `workTotal`, `hitCount`); hits serialized with hex address
  strings (JS-safe) and typed display values; 500-hit preview + paging.
- Vue: **Memory scanner** tab (`src/components/ScannerView.vue`) — process list/filter/attach summary, value
  type/value/max-hits form, progress bar + cancel, refine controls (all five compares), virtualized-ish results
  table with `Load more` paging, session release.
- Tests: `GameBench.ScanFixture` (child process with 64 KiB native block: u32 `0x13579BDF` at +0x100, u32
  `0x2468ACE0` at +0x104, u64 `0xFEDCBA9876543210` at +0x108, UTF-8 marker +0x200, UTF-16 marker +0x280,
  `DE AD 12 EF` +0x300, f32 123.5 +0x400, f64 456.75 +0x408); `GameBench.Engine.Tests` (10 tests: discovery/open,
  read/write round-trip, typed/string/wildcard scans, tiny-chunk boundary overlap, refine all compares + exact,
  max-results truncation, cancellation, progress, `NativeBlock.LiveBlocks` leak check, invalid input);
  `GameBench.Backend.Tests` (3 tests: full handler round-trip paging/release, validation error envelopes,
  cancel-unknown + truncation).
- End-to-end verified through hostfxr (`tauri-csharp-bridge` probe): `scanner.processes` (507 procs),
  `attach` self, `scan` u8 0 cap 3 → 3 hits truncated, `refine` unchanged, `release`.

**Honest gaps carried into M2+**

- Scanner UI is read-only; `ProcessSession.WriteMemory` exists in the engine but no edit/freeze UI or undo
  journal yet.
- With default Linux `kernel.yama.ptrace_scope=1`, `Attach`/`Scan` on a separately-launched game returns a
  permission error with fix instructions (`sudo sysctl kernel.yama.ptrace_scope=0` or `CAP_SYS_PTRACE`);
  child-process fixtures/tests are unaffected. A future launcher/helper could avoid requiring the sysctl.
- Process list includes comm + cmdline and refreshes every 5s; there is no special Proton/Wine parent-child
  labeling yet (search the command line path).
- No snapshot files (`GBS1`), saved tables, pointer scan, or watch/freeze loop yet at M1 time (addressed in M2 §11).
- All readable regions are scanned by default; `regionFilter` exists in the engine constructor but is not yet
  surfaced in the UI/JSON API.
- SIMD-vs-scalar differential fuzz + malformed-`/proc` corpus are minimal so far (Anvil's own SimdSpan width
  ladder covers fallback; our tests cover wildcard/boundary/pattern cases). Add explicit differential tests in
  M2 hardening.
- `Require...` parameter validation messages live in `ScannerHandlers.cs`; method names are case-sensitive.

---

## 11. M2 implementation notes (done)

**Shipped**

- Engine (`src-dotnet/GameBench.Engine/`, still AnvilSharp.Toolkit 0.1.3):
  - `ValueCodec` — shared numeric parse/format/width/mask + little-endian raw↔bytes conversion for all 10 numeric
    types (used by watchers, snapshots, diff, pointer results; ScannerService hit formatting delegates to it).
  - `SnapshotStore` — durable snapshot file format `GBS1`: magic `0x31534247`, version 1, pid, valueType,
    timestamp-ms, varint label, entry count, `(address u64, raw u64)` table, trailing `SimdSpan.Crc32`; written
    via Anvil `GrowBuffer` with atomic temp-file + rename; read via `MemoryMap.OpenRead` + `BinReader` with magic/
    version/CRC/length validation; `Diff` merges sorted entries into changed/added/removed lists (rejects mixed
    value types).
  - `PointerScanner` — exact aligned (8-byte) pointer chain search over writable readable regions, depths 1–8,
    maxResults ≤ 500; level index via `FlatMap<ulong,int,U64>`, chunk buffers via `NativePool` leases, cancellable,
    throttled progress (`ScanProgress`); chains ordered deepest-base → nearest-target slot.
  - `ProcessSession` additions: `/proc/<pid>/cmdline` in `ProcessInfo` (comm truncated names + command paths for
    Proton/Wine/Flatpak), 4-arg `TryReadMemory(..., out errno)`, `DescribeMemoryAccessError(pid, errno)` with
    actionable yama ptrace_scope / CAP_SYS_PTRACE guidance.
- Backend (`src-dotnet/GameBench.Backend/`):
  - `WatchService` — numeric watchlist (add/list/setValue/freeze/undo/remove/clear), undo journal (max 200, matches
    by watch id or global last), 50 ms freeze loop with per-item errors/invalidated sessions, undo clears freeze on
    the restored item, session cache; thread-safe via one lock (timer exceptions swallowed).
  - Saved tables — JSON (version 1) under `StoragePaths.TablesDirectory` (`GAMEBENCH_DATA_DIR` override, default
    `~/.local/share/gamebench/data/tables`), atomic temp write+rename, sanitized names, PID override on load,
    saved value/frozen fallback, `tables.list/delete`.
  - `ScannerService` additions — pointer scan with operation/cancel/progress (`kind: "pointer"`), chain addresses
    hex + base region path; snapshot save/list/diff/delete with numeric-session guard, live-value reads per hit,
    unreadable hit counting, permission error propagation, 500-row previews + totals, corrupt file listing skip;
    `ScannerHandlers` registers `scanner.pointerScan` + `scanner.snapshot.*`.
  - `WatchHandlers` — `watch.*`, `tables.*` JSON validation; `BackendHandlers` adds static `WatchService`.
  - `DescribeProcess` probes memory access at Attach and returns permission error early; summary adds
    `canReadMemory`.
- Frontend:
  - `WatchlistView.vue` tab — watch table (address/type/current/notes/error, edit input + Set, freeze checkbox,
    remove), Undo last edit (count shown), Clear all, auto-refresh 1 s; saved tables card (save, load, delete,
    optional PID override); notices/errors.
  - `ScannerView.vue` — result rows have **Watch** and **Pointers** buttons; results notice; Pointer scan card
    (target/depth/max chains, progress/cancel, chain list with region); Snapshots & diff card (label save, list,
    Before/After selectors, Diff A→B, changed/added/removed tables, delete); auto-refresh processes remains.
  - `bridge.ts` types for WatchResponse, Snapshot*, PointerScanResponse; `App.vue` third tab.
- Fixture/tests: fixture pointer chain at `base+0x610 → base+0x600 → base+0x100`; engine tests 14 (added
  ValueCodec, PointerScanner, SnapshotStore save/load/diff/corruption); backend tests 7 (added watch workflow +
  freeze-reassert + undo, tables round-trip/sanitized name/delete, snapshots save/list/diff/delete, pointer scan
  fixture chain). All 21 tests pass Debug + Release; native leak test still covers scan pools.

**Honest gaps / notes**

- Pointer scanner searches only **exact 8-byte aligned pointers in writable readable regions** (no offset scanning,
  no module-relative base labels beyond reporting the deepest address's `/proc/pid/maps` region path, no multihop
  offset chains like Cheat Engine's `base+offset` pointers). Good for heap/stack/global pointer chains; modules'
  read-only pointer tables are not sources.
- Freeze is a 50 ms timer loop; undo does not journal freeze ticks (explicit `setValue` edits only); undo clears
  freeze on that item. Freeze/set writes use `process_vm_writev`; permission rules same as scanning.
- Snapshot/diff supports numeric scan sessions only; snapshots store raw values read at save time (not full process
  memory images), so the diff is over the scan's hit address set. Corrupt/truncated files fail CRC on load and are
  skipped in lists. Atomic temp+rename is crash-safe on POSIX but not fsync-durable (same as table saves).
- Saved tables use JSON (not binary `[NativeStruct]`); they store entries/types/notes/frozen display values and
  PID(s), not pointer chains or process identity hashes.
- Watch current values refresh by polling `watch.list` (~1 s in UI) rather than push events.
- Managed decompiler (M3) is implemented in §12 and managed edit/compile/apply + linking (M4) in §13;
  native/patch milestones remain planned.

**M2.1 scanner usability follow-up (done in v0.4.1–v0.5.0)**

- `ScanScope` (`AllReadable`, `WritableOnly`) on `ScanEngine.StartScan`/`scanner.scan`; writable-only skips
  non-writable mappings (UI default) to cut false hits for mutable game values; `AllReadable` remains available for
  read-only strings/patterns. Every hit JSON carries `region` (mapping path or `anon (perms)`) looked up from the
  session's `/proc/<pid>/maps` snapshot.
- `ScanEngine.RefreshValues` / `scanner.refreshValues` re-reads live numeric hit values in place, updates the
  baseline `RawValue`, reports `changedCount`/`unreadableCount`, emits `scanner.progress` kind `refresh`, supports
  cancel/operationId, and leaves strings/patterns on their existing Exact refine path.
- Truncation clarity (v0.4.3): `ScanSessionState.InitialTruncated` records whether the initial scan hit
  `MaxResults`; `BuildScanResponse` exposes `maxResults` + `initialTruncated`; handler/UI default `Max hits` is
  50,000 (cap 100,000). Results panel shows the scanned process identity + a launcher-helper warning, an amber
  capped-scan banner (even after later refines), and a 0-candidates checklist (truncated initial list, wrong
  process/type, reloaded save) with Undo refine/Start new scan actions.
- Percentages + ranges (v0.4.4): numeric `ParsedQuery.Parse` accepts inclusive range syntax `min..max`, decoded and
  compared by type (`RangeContains` handles signed/unsigned/float/double and rejects NaN); `ProcessChunk` has a linear
  per-byte range path (still parallel/cancellable/bounded; slower than SIMD exact search); hits store actual matched
  raw values; `Compare(Exact)` on a range keeps values still inside the range; refine/refresh/undo all work on range
  sessions. UI percent syntax normalizes `37%` → `37` (ints) / `0.37` (F32/F64); percentage helper computed from
  numeric input offers `int`, `float range` (0..1 with display-rounding tolerance), `double range`, and scaled
  `int×100` one-click scans (`scanCandidate` fills type/value and scans). Tests cover F32/F64/U32 ranges, refresh,
  Increased refine and invalid range.
- Guided multi-type **Smart scan** (v0.5.0): backend `scanner.multiScan` accepts up to 16 candidate
  `{label, valueType, value}` queries, runs them as independent scan sessions under one operation/cancel token
  (progress events `kind:"smart"` include `label`), returns labeled groups; cleans up created sessions on
  cancel/error. UI derives candidate encodings from a displayed number/percent (raw int/float/double + percentage
  int/float-range/double-range/scaled-int), stores groups (`SmartGroup`), exposes group cards with hit counts,
  changed counts and history depth; `Refresh values`, quick refine and Undo act across all groups (auto-focusing the
  first changed/surviving group); selecting a card drives the existing table/watch/pointer/snapshot session-bound
  actions. `scanner.progress` event gains optional `label`. Smart scan is sequential candidate passes (3–6 scans),
  not a fused multi-query kernel; candidate choices are deterministic heuristics, not ML. Groups are separate
  sessions (snapshot/diff and pointer target use the focused group). Tests: backend `MultiScan_ReturnsCandidateGroupsAndRefreshWorksPerGroup`
  (3 groups including U32 + F32 range + F64 range, distinct sessions, per-group refresh, validation errors). Totals
  now 22 engine + 17 backend = 39 tests.
- Refine history: `RefineScan` pushes the prior hit list/value/query/truncation before replacing state (cap 20);
  `UndoRefine` / `scanner.undoRefine` restores it. History is per scan session and does not undo writes to the
  process.
- Scanner UI: **Memory scope** selector, region column, **Refresh values** button (numeric sessions) with
  changed-row highlighting, quick refine buttons (`Changed`/`Unchanged`/`Increased`/`Decreased`), Undo refine
  button with depth, exact-value prefill from the latest scan/refine, and guided inline hints.
- Process picker clarity (v0.4.2): `ProcessInfo` gains `Executable` (NUL-delimited argv[0] from
  `/proc/<pid>/cmdline`); `scanner.processes` returns `executable`, `displayName`, `kind` (`game`/`launcher`/
  `process`). Wrappers (`reaper`, `pv-adverb`, `srt-bwrap`, `pressure-vessel`, `steam-runtime-*`, shell wrappers)
  classify as `launcher`; `/steamapps/common/` paths and Unity processes classify as `game`; `displayName` prefers
  the executable basename when comm has spaces or is a 15-char truncation (Unity's `Unity Main Thre` →
  `Go Next.x86_64`). UI hides launcher helpers by default with a toggle + hidden-match count, sorts likely games to
  the top, auto-selects the first visible filter result, shows comm alias and selected/attached display names.
- Tests: engine `WritableScope_RefreshValues_And_UndoRefine` (all hits in writable regions, refresh changed count,
  history restore) + argv[0] assertion; backend `WritableScope_RefreshValues_UndoRefine_Workflow` + invalid scope
  error + `ProcessClassificationTests` (reaper/runtime/shell wrappers, Unity game/display name, generic process);
  truncation test asserts `maxResults` + `initialTruncated`. Totals 22 engine + 17 backend = 39 tests.
  Honest gaps: unknown-initial-value full-memory scanning, offset/misaligned scans and fused single-pass
  multi-type kernels are still not implemented (Smart scan runs candidate sessions sequentially); `Refresh values` is numeric-only and
  highlights only the currently loaded preview rows (`changedCount` covers all hits). Range scans are linear per-byte
  (no SIMD range kernel) and wide ranges can hit the result cap quickly; percentages still require the right type
  candidate among the helper choices. No ML candidate-ranking/model is used: scanning remains deterministic.

---

## 12. M3 implementation notes (done)

**Shipped**

- Engine (`src-dotnet/GameBench.Engine/`):
  - `IlDecoder` — all 226 opcodes from `System.Reflection.Emit.OpCodes` (generated static table), decoded with
    Anvil `BinReader` over IL spans; full operand handling: short/long branch targets relative to next
    instruction, switch table (count guard + targets), inline I/I8/R/short forms, variable indices, string/field/
    method/type/token/sig tokens; `IlInstruction` carries offset/size/opcode/flow/operand/raw token/int/float/
    targets.
  - `ManagedAssembly` — maps the PE/assembly file read-only with Anvil `MemoryMap`, creates `PEReader` over the
    mapped pointer (unsafe, no copy), reads ECMA-335 metadata with the in-box `System.Reflection.Metadata`
    `MetadataReader` (pragmatic deviation from hand-rolled table parsing; no extra NuGet package); type/field/
    method enumeration with declaring/nested full names, kinds (class/struct/interface/enum/delegate), base types,
    accessibilities, generics/parameter names/return types via a `SignatureTypeProvider`, IL size; searches;
    resolves method/field/type/user-string tokens and formats operands; local signature decoding; xrefs by
    scanning all method bodies for matching MethodDef/FieldDef tokens; disposal of PEReader/MemoryMap.
  - `CSharpDecompiler` — stack-expression lifting to C-like pseudocode for args/locals/fields/static fields/calls/
    callvirt/newobj/box/cast/isinst/ldftn/arithmetic/logical/comparisons/conv/ldstr/ldnull/ldc values/ret/throw;
    field/method/type resolution for readable expressions; branch/switch/leave emitted as `goto IL_xxxx` + labels;
    local comments (`v0..`); unsupported opcodes annotated and counted; straight-line methods yield plain
    assignments/returns (verified on fixture Add/GetHealth/GetName/IsAlive/Damage/ReadStatic).
- Backend (`DecompilerService` + `DecompilerHandlers`):
  `decompiler.load` (path -> id + info, file/directory/malformed validation), `decompiler.types` (filter +
  offset/limit pages, 500 max), `decompiler.search` (types + methods name match), `decompiler.type` (fields +
  methods details), `decompiler.decompile` (source + IL list + support flags/local types), `decompiler.xrefs`
  (intra-assembly callers with token/offset/opcode), `decompiler.close`; tokens/exposed addresses as hex strings;
  loaded assemblies cached per id with disposal on close; errors wrapped as bridge errors.
- Frontend: `DecompilerView.vue` tab — path open + assembly info card, search types/methods, filterable/paginated
  type browser, type detail (fields + clickable methods), method output with support chip, C-like pseudocode
  code block, callers panel (click caller to decompile) and IL table (offset/opcode/resolved operand); close on
  unmount/Close; `bridge.ts` types; `App.vue` fourth tab.
- Tests/fixtures: `GameBench.DecompilerFixture` compiled C# corpus (`Player` with fields/properties/straight-line
  methods, branch `Pick`, loop `Factorial`, static field, call `Damage`, xref `Caller` -> `Pick`, `MathHelpers`);
  `ManagedAssemblyTests` 6 tests (IL decoder operands/offsets, metadata enumeration/search, straight-line
  decompile assertions, branch/loop labels/goto assertions, FindXrefs, malformed/truncated/random-blob fuzz);
  `DecompilerHandlerTests` 2 tests (load/types/search/type/decompile/xrefs/close round-trip; missing/directory/
  non-managed/bad-token error paths). Totals: 20 engine + 9 backend = 29 tests, Debug + Release green.

**Honest gaps / deviations**

- Metadata tables/signatures use `System.Reflection.Metadata` over Anvil `MemoryMap`; the spec's "parse ECMA-335
  with Anvil BinReader/NativeStruct" was narrowed to Anvil-owned mmap + IL decoding to keep the reader reliable
  without adding dependencies. `IlDecoder` covers every opcode.
- No persistent analysis cache yet (assemblies are cached in memory per backend session; re-opening reparses
  metadata/IL on demand). Still deferred to M5+ hardening after M4.
- Decompiler is a subset: control flow is labels + `goto IL_xxxx` (not structured if/else/while); array init
  (`newarr`/`stelem.*`/`ldelem.*`, e.g. string interpolation lowering), exception handlers/`leave` details,
  `constrained.`/`readonly.` semantic nuances, `calli`, `ldobj`/`stobj`/`initobj`, `ldind`/`stind` families and
  other rare opcodes are annotated as unsupported; locals are `v0…` (no PDB names); no async/iterator state
  machine recovery; local types list comes from signatures when present; parameter names come from metadata
  (fallback `argN`); constructor display is simplified.
- Xrefs scan method bodies for exact token matches inside the same assembly (MethodDef/FieldDef tokens); external
  MemberRef callers and metadata-only references are not resolved to the definition.
- UI accepts a typed file path only (no native file dialog / game directory browser).
- Malformed metadata fuzz covers truncated/random/non-PE blobs; deeper malformed-table/method-body fuzz remains
  future hardening. No assembly editing/compilation (M4) yet.

---

## 13. M4 implementation notes (done)

**Shipped**

- Compiler (`src-dotnet/GameBench.Compiler/`):
  - `CSharpMethodCompiler` — validates editable scope (class/struct, non-nested, non-generic type/method, no
    abstract/interface members, no unknown signature types); generates a C# stub source for the declaring type
    (fields, constructors, method signatures/parameters; skips compiler-generated `<…>k__BackingField` and other
    invalid-identifier members), inserts the user's full method declaration, compiles with Roslyn
    `Microsoft.CodeAnalysis.CSharp` using target DLL folder + `TRUSTED_PLATFORM_ASSEMBLIES` + target DLL references,
    maps diagnostics back to user snippet lines, validates the compiled method exists with matching name, parameter
    count and static/instance/constructor shape (`GBPATCH001`…`GBPATCH006`), returns diagnostics + assembly bytes.
  - `MethodBodyPatcher` — Mono.Cecil reads target + compiled assemblies, copies the compiled method body into the
    target method by metadata token, remaps variable definitions, parameters (`this` + argument indices), types
    (`ByReference`/pointer/array/generic instance/modifiers), methods (generic instances, declarations, imported
    references), fields, branches and exception handlers; writes patched assembly bytes. Unsupported IL forms
    (`calli`, function pointers, generics) fail with explicit diagnostics.
  - `CompileModels` — `CompileDiagnostic(Severity,Id,Message,Line,Column)` + `CompilationResult`.
- Backend (`PatchService`, `DecompilerService`, `WatchService`):
  - `decompiler.decompile` extended with `typeToken`, `declaringType`, and `editTemplate` (canonical method header
    + decompiled body when fully supported, otherwise a `throw new NotImplementedException();` skeleton).
  - `decompiler.previewCompile` — compile-only preview + mapped diagnostics.
  - `decompiler.applyPatch` — compile, read original bytes, patch in memory, write backup copy under
    `${GAMEBENCH_DATA_ROOT}/patches/backups/<id>-<file>`, atomically replace the target DLL (temp + rename in the same
    folder), append a JSONL record (`kind:"apply"`, id, UTC timestamp, assembly path, type/method token + signature,
    backup path, original/patched SHA-256, note) with fsync; on journal failure restores the original DLL and
    throws. Reloads the mapped assembly and returns `restartRequired: true` (running processes keep loaded code).
  - `decompiler.patches` — replays `patches/journal.jsonl` into apply/revert records per assembly, skipping corrupt or
    non-JSON lines; `active` false after a revert record unlinks it.
  - `decompiler.revertPatch` — checks backup SHA-256 against recorded original hash and current DLL SHA-256 against
    the recorded patched hash (refuses if a newer patch/modification is present), atomically restores backup,
    appends a `kind:"revert"` journal record, reloads mapped assemblies with that path.
  - Watch linking — `watch.linkMethod` stores `{assemblyName, assemblyPath, typeName, typeToken, methodToken,
    signature}` on a numeric watch item and returns it in `watch.list` responses; `watch.unlinkMethod` clears it;
    saved tables persist/restore `linkedMethod`.
- Frontend:
  - `DecompilerView.vue` — **Edit & compile** editor (pre-filled template, optional note, Preview compile with
    mapped diagnostics list, Apply patch), patch history panel (active/reverted chips, method signature, timestamp,
    note, backup path, Revert action), **Link to watch…** panel (refreshes watchlist, shows addresses/values/notes
    and current links, one-click Link); output header now also shows declaring type + metadata tokens; tab
    navigation.
  - `WatchlistView.vue` — linked-method card per watch row with **Open in Decompiler** and **Unlink**.
  - `src/lib/navigation.ts` — reactive cross-tab navigation request (`openDecompilerMethod(path, methodToken)`);
    `App.vue` tabs use shared `nav.activeView`; `DecompilerView` consumes a pending request on mount/update by
    loading the assembly path and decompiling the token.
  - `bridge.ts` — `LinkedMethod`, decompile `typeToken/declaringType/editTemplate`, `CompileDiagnostic`,
    `CompilePreviewResponse`, `PatchRecord`, `ApplyPatchResponse`, `PatchesResponse`, `RevertPatchResponse`.
- Tests/fixtures: `PatchHandlerTests` 3 tests — compile preview diagnostics line mapping + wrong-signature rejection;
  apply → patched assembly decompiles to new body and executes in a collectible load context (`Add(6,7)=42`);
  stacked second patch (`a-b`) → revert older refused → revert newer restores prior hash → revert older restores
  exact original bytes/hash and original behavior (`13`); invalid source leaves file untouched; external
  `System.Math` imports remap fine; journal listing skips corrupt lines. Existing table test now also asserts
  link → save → load preserves `linkedMethod` and `unlink` clears it. Totals at M4: 20 engine + 12 backend = 32
  tests; M2.1 scanner usability + process picker + percent/range + smart scan adds 2 engine + 5 backend, and M4.1 discovery adds 2 backend → 41 total, Debug + Release green.

**Honest gaps / deviations**

- Editable scope is one method body on non-generic class/struct types without abstract/interface members and without
  nested/generic types; properties/events are not synthesized in stubs (auto-property backing fields are skipped),
  so editing a method that references an auto-property may need manual field access instead. Generic methods/types,
  strong-name re-signing, and cross-assembly game references (beyond the target folder + runtime references) are not
  surfaced in the UI yet.
- Patches affect the DLL on disk; running processes are not hot-loaded/injected (`restartRequired: true`). A game
  restart (or reinjecting via a future mod loader) picks up the patched DLL.
- Journal stores backup path + hashes/notes rather than raw old/new byte arrays in JSONL; backup files hold original
  bytes. Atomic temp+rename prevents torn DLLs, but a crash after DLL replace and before journal append leaves an
  orphan backup and an unjournaled patched DLL (no two-phase pending marker yet). Revert is intentionally strict
  (backup hash + current patched hash) and does not attempt three-way merge.
- `MethodBodyPatcher` maps exception-handler boundaries and common operands; unusual IL (`calli`, function pointers,
  generic parameters) throws `NotSupportedException` with a bridge diagnostic rather than emitting wrong code.
- Decompiled ↔ live memory links connect a watched address record to method metadata (`assemblyPath` + tokens); they
  do not infer static-field/memory addresses automatically from the decompiled code. The table keeps the path and
  tokens, so after a game update tokens/paths may need relinking.
- Compilation runs in-process in the backend with Roslyn caches loaded on first use (startup/compile latency grows
  vs M3); no separate compile helper process yet. Bundle size increases due to Roslyn + Mono.Cecil dependencies.

**M4.1 process-linked binary discovery + persistent tab views (done in v0.5.1)**

- Backend `BinaryDiscovery` / `decompiler.discover` (`pid`): resolves `/proc/<pid>/exe` and `/proc/<pid>/cwd`,
  scans the game directory (top-level `.dll`/`.exe`/`.so`), `*_Data/Managed` folders (game assemblies ranked first:
  `Assembly-CSharp.dll`, `Assembly-CSharp-firstpass.dll`, other `Assembly-*`), and `/proc/<pid>/maps` paths for
  `.dll`/`.exe` + game-directory `.so`; probes `.dll`/`.exe` candidates with `ManagedAssembly.Open` into
  `managed`/`native`; detects IL2CPP via `GameAssembly.so` or `*_Data/il2cpp_data` (`il2cppLikely`); returns
  executable/game/managed folders and candidate `{path,name,relativePath,source,kind,isManaged,sizeBytes}`. Reuses
  scanner display-name/kind classifiers. Errors on missing process. Native ELF files are listed but not opened by the
  managed decompiler (M5 native milestone); Proton/Wine game roots are not resolved from a Wine process exe yet.
- Frontend Decompiler: **Open from a running game** card (process filter/select, hidden launcher helpers, Find game
  binaries, candidate rows with managed/native chip; managed Open loads into existing workbench); IL2CPP/native
  notice explains why Go Next has no `Managed/*.dll`; manual path fallback retained.
- App tabs remain mounted (`v-show`) instead of `v-if` unmount, preserving Scanner selected/attached process + scan
  session/hits, Decompiler loaded assembly/discovery, Watchlist state across tab switches; Scanner/Watchlist polls
  check the active tab.
- Tests: `Discover_CurrentProcess_ReturnsExecutableAndCandidates`, `CollectCandidates_FindsManagedGameAssembliesAndIl2CppMarkers`
  (temp Mono-style + IL2CPP-style game folders); totals 22 engine + 19 backend = 41 tests.

---

## 14. M5 implementation notes (done)

**Shipped**

- Engine (`src-dotnet/GameBench.Engine/`):
  - `ElfBinary` — opens ELF64 little-endian x86-64 with Anvil `MemoryMap`; validates magic/class/endian/version/machine
    (graceful `InvalidDataException` for malformed/wrong-arch/truncated); parses program headers, section headers
    (names/flags/addr/offset/size/link/info/entsize), `.symtab`/`.dynsym` symbols via linked string tables, `.rela.*`
    relocations, PLT stub mapping (`ff 25 disp32` -> GOT relocation symbol), imports (normalized base names), and
    printable `.rodata` strings; virtual read + executable/mapped address queries.
  - `X64Decoder` — hand-written deterministic decoder subset: legacy/REX/66/F2/F3 prefixes, ModRM/SIB/displacements
    (incl. RIP-relative), common ALU/mov/lea/movsx/movzx/imul/shift/group/test/cmp/jcc/jmp/call/push/pop/ret/leave/
    setcc/cmov/in/out? (no) plus SSE move/xor/add and CET endbr no-ops; unknown/truncated encodings return an explicit
    unsupported `db` instruction with reason/length (never panic/guess).
  - `NativeBinary` — function discovery from defined FUNC symbols, ELF entry, and direct call targets (recursive
    reachable, max 1000 functions); recursive-descent CFG blocks (max 512/function, 512 instr/block) with branch/
    fallthrough edges; direct call/jump/string/data RIP-relative xrefs + caller index; per-binary analysis cache;
    summary/info counts; paged/filtered functions and strings; function detail with pseudo-C, assembly text, blocks,
    instructions, calls, references/callers.
  - `NativeLifter` — deterministic pseudo-C subset: ABI arg register expressions, stack locals `local_<off>`,
    symbolic regs, mov/movzx/movsx/lea, add/sub/imul/and/or/xor/shifts/inc/dec/not/neg, cmp/test + jcc conditions,
    push/pop frame tracking, direct/indirect calls with argument expressions, goto labels for CFG, return; explicit
    `// unsupported:` comments and counts for rare/SSE/cmov/etc; full annotated assembly fallback.
- Backend (`NativeService` + `NativeHandlers`) — `native.load` (path validation, ELF errors -> bridge errors, info +
  imports/sections), `native.functions`, `native.function`, `native.strings`, `native.close` with per-binary cache;
  binary discovery candidates gain `isElf`; UI opens native ELF from discovery or path.
- Frontend: Bridge demo tab removed (three tabs: Memory scanner / Watchlist / Decompiler; default Scanner); Decompiler
  adds **Native ELF workbench** (path open, ELF/imports info, filterable function list with paging, pseudo-C/calls/
  strings/xrefs/callers/CFG/assembly table with unsupported highlighting, filterable `.rodata` strings) and **Open
  ELF** on discovered native candidates; IL2CPP notice updated to guide opening native ELF.
- Tests/fixtures: `tests/GameBench.NativeFixture/native_fixture.c` compiled at test time (`gcc`/`clang`, `-O0
  -fno-pie -no-pie -fno-asynchronous-unwind-tables -fno-stack-protector -fcf-protection=none`); engine
  `NativeBinaryTests` 4 tests (ELF metadata/imports/strings/relocations, decoder ops/fuzz fallback, full fixture
  function/CFG/xref/pseudo-C assertions, malformed/wrong-arch rejection); backend `NativeHandlerTests` 2 tests
  (`native.*` round-trip, invalid inputs/errors). Totals: **26 engine + 21 backend = 47 tests**, Debug + Release green.

**Honest gaps / deviations**

- Decoder/lifter is intentionally a subset: common compiler output works (fixture corpus at -O0), but optimized C++
    game code with heavy SSE/AVX, jump tables, exceptions, varargs, C++ virtual dispatch, and indirect flows will
    show annotated unsupported instructions or skip edges; indirect jump tables are not resolved into CFG edges.
- Pseudo-C is best-effort symbolic lifting (not typed SSA); register/stack names are heuristic (`argN`/`local_X`/`rax`),
    call argument counts come from assigned ABI registers, no type/signature recovery; assembly listing is the
    source of truth when `N approximated` is shown.
- Function analysis is capped (1000 functions, 512 blocks/function, 512 instructions/block); stripped huge binaries
    list reachable functions from entry/call targets within the cap; persistent GBC1 disk analysis cache is deferred
    (analysis cached per loaded `NativeBinary` in memory).
- ELF only (Linux x86-64 executable/shared object); no PE/Wine/Proton native analysis yet (M7). Import resolution
    covers `.rela.plt`/PLT stubs; unusual PLT layouts may show `sub_...` labels instead of import names.
- Native live patch/debug/module injection is M6; M5 is read-only analysis. Managed assembly workbench and native
    workbench are separate states; native functions are not yet linked to live process addresses/watch items.

---

## 15. M6 implementation notes (done)

**Shipped**

- Engine: `X64Assembler` (labels, relative jmp/call/jcc, mov imm, xor/inc/dec/add/sub eax, push/pop, db/hex,
  `BuildAbsoluteJump` 14-byte trampoline, `BuildRelativeJump`, explicit errors); `PtraceDebugger` (ptrace via
  `Anvil.Interop.DynamicLibrary`: attach/wait/continue/single-step/detach, registers, PEEK/POKE data/user, DR0/DR6/
  DR7 watchpoint, siginfo, `InjectSharedLibrary` remote dlopen with stack scratch/return trap and OrigRax=-1
  syscall-restart workaround); `NativeDebugSession` (INT3 breakpoints with step-over/reinsert, hardware write
  watchpoint, stop classification, timeout wait, detach cleanup).
- Backend: `NativePatchService` (`native.assemble`, ELF/PE disk patch at executable VA with backup + atomic replace +
  `patches/native-journal.jsonl` + hash-guarded revert; live process patch via ptrace with journaled original bytes
  and current-byte guard; corrupt/partial journal lines skipped); `NativeDebugService` + handlers; `ModService`
  (`mod.compile` gcc/clang diagnostics to `data/mods/<id>/<name>.so`, `mod.inject` remote dlopen, `mod.list`);
  consolidated `NativeHandlers`.
- Frontend Decompiler: **Native patch & journal**, **Live ptrace debugger** (attach/detach, breakpoint/watchpoint,
  continue/step/wait, stop info, register chips), **Native mod compile & inject**, copy pseudo-C / download report.
- Fixtures/tests: `native_process.c` interactive fixture; engine `NativeDebuggerTests` (breakpoint/step/registers/
  detach, hardware watchpoint, remote dlopen constructor marker); backend `NativePatchHandlerTests` (ELF patch/run/
  revert/corrupt journal, live patch/revert + mod compile/inject marker, debug handler round-trip). Totals 32 engine +
  26 backend = 58 tests.

**Honest gaps**

- Single-thread tracee focus; multi-thread games may stop only one thread and remote dlopen is unsafe if other
  threads hold loader locks. No all-thread seize, signal UI, conditional breakpoints, read/execute watchpoints, or
  stack/hex editor.
- One hardware write watchpoint (DR0); live memory patches vanish with the process; disk journal still has the
  rename-before-journal crash window (orphan backup/unjournaled patch), hinted in docs.
- Mod compile requires system gcc/clang and ABI-compatible headers; injection assumes libc `dlopen` and stack
  scratch; hardened/static targets fail gracefully. No hook framework/unload/ABI generation.
- Single-player/offline boundary; no anti-cheat/online bypass.

---

## 16. M7 implementation notes (done)

**Shipped**

- `PeBinary` PE32+ x86-64 parser via Anvil `MemoryMap`: DOS/PE/COFF validation, optional header image base/entry
  RVA/SizeOfImage/directories, sections, imports/IAT thunk names/VA, exports names/ordinals/forwarders, printable
  strings, entry-point decode, VA→raw executable mapping; `PeService` (`pe.load|close`); PE disk patch/revert kinds
  `pe-apply`/`pe-revert`; discovery `isPe` + `Open PE`; Decompiler **PE analysis & patching** card; copy/download
  actions; `docs/PERFORMANCE.md` perf/RSS + security/robustness review.
- Fixture/tests: `pe_fixture.c` compiled with clang+lld-link; engine `NativePeAndAssemblerTests` 3 tests; backend
  `PeHandlerTests` 2 tests; totals 32 engine + 26 backend = 58 tests.

**Honest gaps**

- PE support is analysis + on-disk file patching (PE32+ x86-64); live PE process memory/debug/patch and Wine/Proton
  injection/hooking strategy are deferred to M8 hardening. Automated CI validates PE parse + file patch/revert, not
  execution under Wine/Proton; Proton game-root detection from a Wine process exe remains heuristic.
- No PE32 (32-bit)/ARM64/TLS/callbacks/richer relocations; persistent disk analysis cache and managed hot-load remain
  deferred.
