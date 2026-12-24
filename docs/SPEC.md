# GameBench — local game workbench (SPEC)

Status: **PARKED — design contract.** The decompiler/memory-scanner engines are not started; this file records
the agreed direction so work can resume later. The first prerequisite — the Tauri ⇄ C# bridge + Vue shell (M0) —
is implemented in this repo (`src-tauri/`, `src-dotnet/GameBench.Backend/`) with the reusable bridge in the sibling
repo [`../tauri-csharp-bridge/`](../tauri-csharp-bridge/README.md).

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
| **M1 — Process session + scan core** | Process picker/attach, maps parser, typed/pattern scans, refine predicates, results table, cancellation/progress; Scanner view in UI | Controlled target-process fixture; SIMD-vs-scalar differential tests; end-to-end invoke from Vue |
| **M2 — Watch/freeze/snapshots/pointer scan** | Watchlist, freeze/edit with undo, snapshots + diff, saved tables, pointer-chain scan | Persistence round-trip + kill recovery; permission-failure UX; no GC hot-path leaks |
| **M3 — Managed decompiler (metadata/IL)** | ECMA-335 reader, IL disassembly, C# decompilation for common patterns, assembly tree/search/xrefs, analysis cache | Corpus of compiled C# methods with normalized expectations; malformed assembly fuzz; viewer UI |
| **M4 — Managed edit/compile/apply + linking** | In-app edit, Roslyn compile helper + diagnostics, DLL replace/backup/journal, restart/hot-load path; decompiled ↔ live memory links | End-to-end modify a sample C# game/test assembly, load, verify in memory; backup/revert tests |
| **M5 — Native ELF decompiler-lite** | ELF loader, x86-64 decoder, CFG/function recovery, xrefs/strings, IR + pseudo-C for common ops with asm fallback; analysis cache | Corpus of compiled C snippets; deterministic analysis; graceful unsupported-op fallback |
| **M6 — Native live patch/debug + mod modules** | Breakpoints/step/registers/watchpoints, byte patch assembler/trampolines, patch journal/revert; native mod module compile/inject (ELF) | Patch/verify/revert on fixture binaries/processes; crash-recovery of journal; updated demo game test |
| **M7 — Proton/PE + polish** | PE/Wine/Proton support (analysis + memory + patch strategy), rich UI linking/notes/export, performance/hardening | Proton fixture; full e2e; perf/RSS budgets; security/robustness review |
| **M8 — Release hardening** | Packaging, installer, docs/user guide, CI, AotSmoke for standalone engine binaries, permissions guidance | Package launch test; all gates green; known limits documented |

Engine building order is **M0 bridge (done) → M1/M2 memory scanner → M3/M4 managed → M5/M6 native → M7/M8**.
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
- **Roslyn in the bridge process:** may require a JIT/helper process for compilation; keep compile isolated from
  scanning. Decide in M4.
- **Anti-cheat/online games** unsupported; tool should refuse/warn for protected processes where detectable and
  document the single-player/offline boundary.
- **Name & branding:** `GameBench` is a placeholder.
- **Unpark criteria:** when ready, first milestone is M1 (memory scanner core) with the bridge already in place.
