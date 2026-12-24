# Performance, RSS & security review notes (M7)

These are **indicative local measurements**, not CI-enforced microbenchmarks. Re-measure after major changes.

## Local measurements (Linux x86-64, Ryzen 5600X dev host)

| Operation | Observed |
|---|---|
| Full engine test suite (32 tests, includes compiling C fixtures + ptrace/mod tests) | ~4 s (Debug/Release) |
| Full backend test suite (26 tests, includes C/ELF/PE fixtures + handler round-trips) | ~2 s |
| `NativeBinary.Open` on compiled C fixture (ELF parser + function/CFG/lifter analysis) | tens of ms |
| `NativeBinary.Open` on `GameAssembly.so` (~195 MiB, IL2CPP) | ~1.4 s wall, 1,000 functions analyzed (cap), 8,000 strings cap |
| Scanner scan throughput | multi-worker SIMD chunk scan; unchanged from M1/M2 budgets (not re-benchmarked here) |
| Memory footprint | ELF/PE files are mmaped with Anvil `MemoryMap`; native analysis copies the file once into a managed byte array for random-access decoding (≈ 2× file size transiently; GameAssembly.so ~390 MiB peak during open). Scanner chunk buffers are leased from `Anvil.Memory.NativePool`. |
| Release package | ~8.5 MB tarball before M6/M7; .NET backend includes Roslyn + Mono.Cecil + engine/compiler assemblies |

## Budgets / guardrails

- Native ELF files are capped at 512 MiB, PE at 256 MiB; function analysis is capped at 1,000 functions initially
  (512 blocks/function, 512 instructions/block) with on-demand analysis for selected functions and string scans
  capped at 8,000 (ELF) / 5,000 (PE) strings.
- Scan hits default 50,000 (`Max hits`), hard cap 100,000; result preview paging 500.
- Mod source capped at 256 KiB; compiler timeout 30 s; patch payload capped at 4,096 bytes.
- Debugger waits are bounded by timeout (default 2 s, clamp 30 s) and return `running` rather than blocking forever.
- File patches use temp-file + rename and preserve Unix file mode; backups and hashes are written before journal
  append, and journal append failure rolls the target file back.

## Security / robustness review

- **Local only:** no network/HTTP server, no remote backend; Tauri webview ↔ in-process C# via hostfxr.
- **Permissions:** ptrace/attach diagnostics reuse the yama `ptrace_scope` / `CAP_SYS_PTRACE` guidance; nothing
  escalates privileges silently. Debugger/injector are best-effort single-thread tools.
- **Writes are explicit and journaled:** watchlist `Set`/`Freeze` are explicit; managed DLL patches and native
  ELF/PE/process patches create backups/journal and verify current/backup hashes on revert (refusing out-of-order
  reverts). Live process patches disappear with the process. Patch journal skips corrupt/partial lines.
- **Bounds & malformed input:** ELF/PE/decoder tests cover truncated/random/wrong-architecture inputs; decoder
  random-byte fuzz never throws; unsupported opcodes become explicit `db`/annotations; archive/zip/strings loops
  are bounded; compile/injection paths validate paths and lengths.
- **Scope:** single-player/offline only. No anti-cheat/online bypass, stealth, server tooling, or protected-process
  circumvention. IL2CPP/PE live hooking and Wine/Proton injection remain out of scope for automated coverage.
- **Known residual risks:** native lifting is a subset (optimized game code may show approximated output); remote
  `dlopen` injection assumes a cooperative single-thread libc/loader; persistent disk caches and full multi-thread
  ptrace are deferred to hardening.
