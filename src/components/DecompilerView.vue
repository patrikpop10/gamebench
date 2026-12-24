<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from "vue";
import {
  call,
  type ApplyPatchResponse,
  type CompilePreviewResponse,
  type DecompilerAssemblyInfo,
  type DecompilerBinaryCandidate,
  type DecompilerDecompileResponse,
  type DecompilerDiscoveryResponse,
  type DecompilerLoadResponse,
  type DecompilerMethodSearchHit,
  type DecompilerSearchResponse,
  type DecompilerTypeDetail,
  type DecompilerTypesResponse,
  type DecompilerXref,
  type DecompilerXrefsResponse,
  type ManagedMethodInfo,
  type ManagedTypeSummary,
  type ModCompileResponse,
  type ModInjectResponse,
  type NativeAssembleResponse,
  type NativeBinaryInfoJson,
  type NativeDebugAttachResponse,
  type NativeDebugRegisters,
  type NativeDebugStopResponse,
  type NativeFunctionDetailResponse,
  type NativeFunctionsResponse,
  type NativeFunctionSummaryJson,
  type NativeLoadResponse,
  type NativePatchListResponse,
  type NativePatchRecord,
  type NativePatchRevertResponse,
  type NativeStringsResponse,
  type PatchRecord,
  type PeBinaryInfoJson,
  type PeLoadResponse,
  type PatchesResponse,
  type RevertPatchResponse,
  type ScannerProcess,
  type WatchItem,
  type WatchResponse,
} from "../lib/bridge";
import { nav } from "../lib/navigation";

const pathInput = ref("");
const openBusy = ref(false);
const openError = ref("");
const assemblyId = ref<string | null>(null);
const assemblyInfo = ref<DecompilerAssemblyInfo | null>(null);

// Running-game discovery: resolve the process executable, game folder, Managed assemblies and maps.
const gameProcesses = ref<ScannerProcess[]>([]);
const gameProcessFilter = ref("");
const gameShowLaunchers = ref(false);
const gameSelectedPid = ref<number | null>(null);
const gameProcessesBusy = ref(false);
const gameProcessError = ref("");
const discovery = ref<DecompilerDiscoveryResponse | null>(null);
const discoverBusy = ref(false);
const discoverError = ref("");
let discoverCounter = 0;
let discoverTimer: number | null = null;
let gameRefreshTimer: number | null = null;

// Native ELF explorer (M5).
const nativePathInput = ref("");
const nativeId = ref<string | null>(null);
const nativeInfo = ref<NativeBinaryInfoJson | null>(null);
const nativeBusy = ref(false);
const nativeError = ref("");
const nativeFunctions = ref<NativeFunctionSummaryJson[]>([]);
const nativeFunctionTotal = ref(0);
const nativeFunctionFilter = ref("");
const nativeFunctionsBusy = ref(false);
const nativeFunctionsError = ref("");
const nativeSelectedFunction = ref<NativeFunctionDetailResponse | null>(null);
const nativeSelectedName = ref("");
const nativeFunctionBusy = ref(false);
const nativeFunctionError = ref("");
const nativeStrings = ref<Array<{ address: string; value: string }>>([]);
const nativeStringTotal = ref(0);
const nativeStringFilter = ref("");
const nativeStringsBusy = ref(false);
const nativeStringsError = ref("");

// M6: native patches, debugger, mod compile/inject. M7: PE analysis.
const patchTarget = ref<"elf" | "pe" | "process">("elf");
const patchAddress = ref("");
const patchPid = ref("");
const patchSource = ref("mov eax, 42\nret");
const patchAssembler = ref(true);
const patchNote = ref("");
const patchPreview = ref<NativeAssembleResponse | null>(null);
const patchBusy = ref(false);
const nativePatchError = ref("");
const nativePatchNotice = ref("");
const nativePatches = ref<NativePatchRecord[]>([]);
const patchRevertBusy = ref<string | null>(null);

const debugPid = ref("");
const debugSessionId = ref<string | null>(null);
const debugRegisters = ref<NativeDebugRegisters | null>(null);
const debugStop = ref<NativeDebugStopResponse | null>(null);
const debugBreakpointAddress = ref("");
const debugWatchpointAddress = ref("");
const debugWatchLength = ref(4);
const debugTimeoutMs = ref(2000);
const debugBusy = ref(false);
const debugError = ref("");
const debugNotice = ref("");

const modName = ref("gamebench_mod");
const modSource = ref("");
const modExtraFlags = ref("");
const modBusy = ref(false);
const modError = ref("");
const modNotice = ref("");
const modResult = ref<ModCompileResponse | null>(null);
const modInjectPid = ref("");
const modInjectPath = ref("");

const pePathInput = ref("");
const peId = ref<string | null>(null);
const peInfo = ref<PeBinaryInfoJson | null>(null);
const peBusy = ref(false);
const peError = ref("");
const nativeDetailNotice = ref("");
const nativeDetailError = ref("");
const debugWatchOptions = [1, 2, 4, 8];

const types = ref<ManagedTypeSummary[]>([]);
const typeTotal = ref(0);
const typeFilter = ref("");
const typesBusy = ref(false);
const typesError = ref("");

const searchQuery = ref("");
const searchBusy = ref(false);
const searchError = ref("");
const searchResult = ref<DecompilerSearchResponse | null>(null);

const selectedType = ref<DecompilerTypeDetail | null>(null);
const typeBusy = ref(false);
const typeError = ref("");

const decompiled = ref<DecompilerDecompileResponse | null>(null);
const methodBusy = ref(false);
const methodError = ref("");
const selectedMethodName = ref("");

const xrefs = ref<DecompilerXrefsResponse | null>(null);
const xrefsBusy = ref(false);
const xrefsError = ref("");

// Managed edit / compile / apply state.
const editOpen = ref(false);
const editSource = ref("");
const editNote = ref("");
const preview = ref<CompilePreviewResponse | null>(null);
const compileBusy = ref(false);
const applyBusy = ref(false);
const patchNotice = ref("");
const patchError = ref("");
const patches = ref<PatchRecord[]>([]);
const patchesBusy = ref(false);
const patchesError = ref("");
const revertBusy = ref<string | null>(null);

// One-click managed method recipes ("simple mods").
const simpleModValue = ref("");
const simpleModBusy = ref<string | null>(null);
const simpleModNotice = ref("");
const simpleModError = ref("");

// One-click native function recipes ("simple mods").
const nativeModValue = ref("");
const nativeModBusy = ref<string | null>(null);
const nativeModNotice = ref("");
const nativeModError = ref("");

// Live watchlist linking state.
const linkPanelOpen = ref(false);
const watches = ref<WatchItem[]>([]);
const watchesBusy = ref(false);
const linkError = ref("");
const linkNotice = ref("");
const linkBusyId = ref<string | null>(null);

const busy = computed(
  () =>
    openBusy.value ||
    typesBusy.value ||
    searchBusy.value ||
    typeBusy.value ||
    methodBusy.value ||
    xrefsBusy.value ||
    compileBusy.value ||
    applyBusy.value ||
    simpleModBusy.value !== null ||
    nativeModBusy.value !== null ||
    patchesBusy.value ||
    revertBusy.value !== null ||
    gameProcessesBusy.value ||
    discoverBusy.value ||
    nativeBusy.value ||
    nativeFunctionBusy.value ||
    patchBusy.value ||
    debugBusy.value ||
    modBusy.value ||
    peBusy.value,
);

const simpleNumericReturnTypes = new Set([
  "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong",
  "float", "double", "decimal", "nint", "nuint",
  "System.SByte", "System.Byte", "System.Int16", "System.UInt16",
  "System.Int32", "System.UInt32", "System.Int64", "System.UInt64",
  "System.Single", "System.Double", "System.Decimal", "System.IntPtr", "System.UIntPtr",
]);

const simpleReturnType = computed(() => decompiled.value?.returnType ?? "");
const simpleIsVoid = computed(
  () => simpleReturnType.value === "void" || simpleReturnType.value === "System.Void",
);
const simpleIsBool = computed(
  () => simpleReturnType.value === "bool" || simpleReturnType.value === "System.Boolean",
);
const simpleIsNumeric = computed(() => simpleNumericReturnTypes.has(simpleReturnType.value));
const simpleIsString = computed(
  () => simpleReturnType.value === "string" || simpleReturnType.value === "System.String",
);
const simpleIsFloating = computed(
  () => ["float", "double", "decimal", "System.Single", "System.Double", "System.Decimal"].includes(simpleReturnType.value),
);

const simpleModHeader = computed(() => {
  const template = decompiled.value?.editTemplate ?? "";
  const lines = template.replace(/\r\n/g, "\n").split("\n");
  const openIndex = lines.findIndex((line) => line.trim() === "{");
  if (openIndex <= 0) return "";
  return lines.slice(0, openIndex).join("\n").trim();
});

const simpleModEditable = computed(
  () =>
    decompiled.value !== null &&
    !decompiled.value.isGeneric &&
    !decompiled.value.isAbstract &&
    !decompiled.value.isConstructor &&
    simpleModHeader.value.length > 0,
);

const simpleModCustomInvalid = computed(() => {
  const raw = simpleModValue.value.trim();
  if (!raw) return true;
  return simpleIsFloating.value
    ? !/^[-+]?(?:\d+\.?\d*|\.\d+)$/.test(raw)
    : !/^[-+]?\d+$/.test(raw);
});

const activeNativeFilePatches = computed(() => {
  const path = nativeInfo.value?.path;
  if (!path) return [];
  return nativePatches.value.filter((patch) => patch.active && patch.filePath === path);
});

const nativeSelectedSize = computed(() => nativeSelectedFunction.value?.size ?? 0);

const nativeModCustomInvalid = computed(() => {
  const raw = nativeModValue.value.trim();
  if (!/^-?\d+$/.test(raw)) return true;
  const value = Number(raw);
  return !Number.isFinite(value) || value < -2147483648 || value > 4294967295;
});

const gameMatchingProcesses = computed(() => {
  const query = gameProcessFilter.value.trim().toLowerCase();
  if (!query) return gameProcesses.value;
  return gameProcesses.value.filter(
    (p) =>
      p.name.toLowerCase().includes(query) ||
      (p.displayName ?? "").toLowerCase().includes(query) ||
      (p.executable ?? "").toLowerCase().includes(query) ||
      String(p.pid).includes(query) ||
      p.cmdline.toLowerCase().includes(query),
  );
});

const gameHiddenLauncherCount = computed(() =>
  gameShowLaunchers.value
    ? 0
    : gameMatchingProcesses.value.filter((p) => p.kind === "launcher").length,
);

const gameVisibleProcesses = computed(() => {
  const visible = gameShowLaunchers.value
    ? gameMatchingProcesses.value
    : gameMatchingProcesses.value.filter((p) => p.kind !== "launcher");
  const rank: Record<string, number> = { game: 0, process: 1, launcher: 2 };
  return [...visible].sort((a, b) => {
    const byKind = (rank[a.kind ?? "process"] ?? 1) - (rank[b.kind ?? "process"] ?? 1);
    if (byKind !== 0) return byKind;
    const byName = (a.displayName ?? a.name).localeCompare(b.displayName ?? b.name, undefined, {
      sensitivity: "base",
    });
    return byName !== 0 ? byName : a.pid - b.pid;
  });
});

watch(gameVisibleProcesses, (visible) => {
  if (!visible.length) return;
  if (
    gameSelectedPid.value === null ||
    !visible.some((p) => p.pid === gameSelectedPid.value)
  ) {
    gameSelectedPid.value = visible[0]?.pid ?? null;
  }
});

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function formatFileSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  const units = ["KiB", "MiB", "GiB"];
  let value = bytes;
  let unit = -1;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value.toFixed(value >= 10 ? 0 : 1)} ${units[unit]}`;
}

function gameProcessLabel(p: ScannerProcess): string {
  const tag =
    p.kind === "game"
      ? "[likely game] "
      : p.kind === "launcher"
        ? "[launcher/helper] "
        : "";
  const shown = p.displayName || p.name;
  const alias = p.displayName && p.displayName !== p.name ? ` (${p.name})` : "";
  const cmd = p.cmdline ? ` · ${p.cmdline.length > 90 ? `${p.cmdline.slice(0, 89)}…` : p.cmdline}` : "";
  return `${tag}${shown} · pid ${p.pid}${alias}${cmd}`;
}

async function loadGameProcesses(silent = false): Promise<void> {
  if (!silent) {
    gameProcessesBusy.value = true;
    gameProcessError.value = "";
  }
  try {
    const response = await call<{ processes: ScannerProcess[] }>("scanner.processes");
    gameProcesses.value = response.processes;
    if (
      gameSelectedPid.value !== null &&
      !gameProcesses.value.some((p) => p.pid === gameSelectedPid.value)
    ) {
      gameSelectedPid.value = null;
    }
  } catch (error) {
    if (!silent) gameProcessError.value = errorMessage(error);
  } finally {
    if (!silent) gameProcessesBusy.value = false;
  }
}

async function discoverGame(pidOverride?: number): Promise<void> {
  const pid = pidOverride ?? gameSelectedPid.value;
  if (pid === null) return;
  const token = ++discoverCounter;
  discoverBusy.value = true;
  discoverError.value = "";
  try {
    const response = await call<DecompilerDiscoveryResponse>(
      "decompiler.discover",
      { pid },
    );
    if (token !== discoverCounter || pid !== gameSelectedPid.value) return;
    discovery.value = response;
  } catch (error) {
    if (token !== discoverCounter || pid !== gameSelectedPid.value) return;
    discovery.value = null;
    discoverError.value = errorMessage(error);
  } finally {
    if (token === discoverCounter) discoverBusy.value = false;
  }
}

const recommendedCandidate = computed<DecompilerBinaryCandidate | null>(() => {
  const candidates = discovery.value?.candidates ?? [];
  if (!candidates.length) return null;
  const managed = candidates.filter((candidate) => candidate.isManaged);
  const preferredManaged =
    managed.find((candidate) => /assembly-csharp/i.test(candidate.name)) ??
    managed.find((candidate) => /^assembly-/i.test(candidate.name)) ??
    managed[0];
  if (preferredManaged) return preferredManaged;
  const elfs = candidates.filter((candidate) => candidate.isElf);
  const gameAssembly = elfs.find((candidate) => /gameassembly/i.test(candidate.name));
  if (gameAssembly) return gameAssembly;
  if (elfs.length) return elfs[0];
  const pe = candidates.find((candidate) => candidate.isPe);
  if (pe) return pe;
  return null;
});

function recommendedActionLabel(candidate: DecompilerBinaryCandidate): string {
  if (candidate.isManaged) return "Open C# assembly";
  if (candidate.isElf) return "Open native binary";
  if (candidate.isPe) return "Open PE file";
  return "Open file";
}

function openRecommendedCandidate(): void {
  const candidate = recommendedCandidate.value;
  if (candidate) openDiscoveredBinary(candidate);
}

function openDiscoveredBinary(candidate: DecompilerBinaryCandidate): void {
  if (busy.value) return;
  if (candidate.isManaged) {
    void openAssembly(candidate.path);
  } else if (candidate.isElf) {
    void openNativeBinary(candidate.path);
  } else if (candidate.isPe) {
    void openPeBinary(candidate.path);
  }
}

function resetNativeView(): void {
  nativeFunctions.value = [];
  nativeFunctionTotal.value = 0;
  nativeFunctionFilter.value = "";
  nativeFunctionsError.value = "";
  nativeSelectedFunction.value = null;
  nativeSelectedName.value = "";
  nativeFunctionError.value = "";
  nativeStrings.value = [];
  nativeStringTotal.value = 0;
  nativeStringFilter.value = "";
  nativeStringsError.value = "";
  nativeModValue.value = "";
  nativeModNotice.value = "";
  nativeModError.value = "";
  nativeModBusy.value = null;
}

async function openNativeBinary(pathOverride?: string): Promise<boolean> {
  const path = (pathOverride ?? nativePathInput.value).trim();
  if (!path) {
    nativeError.value = "Enter a local ELF executable or .so path first";
    return false;
  }
  nativePathInput.value = path;
  nativeBusy.value = true;
  nativeError.value = "";
  try {
    if (nativeId.value) {
      const oldId = nativeId.value;
      await call("native.close", { binaryId: oldId }).catch(() => undefined);
      nativeId.value = null;
      nativeInfo.value = null;
    }
    const response = await call<NativeLoadResponse>("native.load", { path });
    nativeId.value = response.binaryId;
    nativeInfo.value = response.info;
    nativePathInput.value = response.info.path;
    patchTarget.value = "elf";
    await loadNativePatches();
    resetNativeView();
    await Promise.all([loadNativeFunctions(true), loadNativeStrings(true)]);
    return true;
  } catch (error) {
    nativeError.value = errorMessage(error);
    return false;
  } finally {
    nativeBusy.value = false;
  }
}

async function closeNativeBinary(): Promise<void> {
  const id = nativeId.value;
  if (!id) return;
  try {
    await call("native.close", { binaryId: id });
  } catch {
    // ignore close errors
  }
  nativeId.value = null;
  nativeInfo.value = null;
  resetNativeView();
  nativeError.value = "";
}

async function loadNativeFunctions(reset: boolean): Promise<void> {
  if (!nativeId.value) return;
  nativeFunctionsBusy.value = true;
  nativeFunctionsError.value = "";
  try {
    const response = await call<NativeFunctionsResponse>("native.functions", {
      binaryId: nativeId.value,
      filter: nativeFunctionFilter.value.trim() || undefined,
      offset: reset ? 0 : nativeFunctions.value.length,
      limit: 200,
    });
    nativeFunctions.value = reset
      ? response.functions
      : [...nativeFunctions.value, ...response.functions];
    nativeFunctionTotal.value = response.total;
    if (reset) {
      nativeSelectedFunction.value = null;
      nativeSelectedName.value = "";
      nativeFunctionError.value = "";
    }
  } catch (error) {
    nativeFunctionsError.value = errorMessage(error);
  } finally {
    nativeFunctionsBusy.value = false;
  }
}

async function selectNativeFunction(fn: NativeFunctionSummaryJson): Promise<void> {
  if (!nativeId.value) return;
  nativeFunctionBusy.value = true;
  nativeFunctionError.value = "";
  nativeModNotice.value = "";
  nativeModError.value = "";
  nativeModValue.value = "";
  try {
    nativeSelectedFunction.value = await call<NativeFunctionDetailResponse>(
      "native.function",
      { binaryId: nativeId.value, address: fn.address },
    );
    nativeSelectedName.value = fn.name;
  } catch (error) {
    nativeFunctionError.value = errorMessage(error);
  } finally {
    nativeFunctionBusy.value = false;
  }
}

async function loadNativeStrings(reset: boolean): Promise<void> {
  if (!nativeId.value) return;
  nativeStringsBusy.value = true;
  nativeStringsError.value = "";
  try {
    const response = await call<NativeStringsResponse>("native.strings", {
      binaryId: nativeId.value,
      filter: nativeStringFilter.value.trim() || undefined,
      offset: reset ? 0 : nativeStrings.value.length,
      limit: 200,
    });
    nativeStrings.value = reset
      ? response.strings
      : [...nativeStrings.value, ...response.strings];
    nativeStringTotal.value = response.total;
  } catch (error) {
    nativeStringsError.value = errorMessage(error);
  } finally {
    nativeStringsBusy.value = false;
  }
}

function resetMethodAux(): void {
  editOpen.value = false;
  editSource.value = "";
  editNote.value = "";
  preview.value = null;
  patchNotice.value = "";
  patchError.value = "";
  linkPanelOpen.value = false;
  linkError.value = "";
  linkNotice.value = "";
  simpleModValue.value = "";
  simpleModBusy.value = null;
  simpleModNotice.value = "";
  simpleModError.value = "";
}

function resetAssemblyView(): void {
  types.value = [];
  typeTotal.value = 0;
  typeFilter.value = "";
  searchQuery.value = "";
  searchResult.value = null;
  selectedType.value = null;
  decompiled.value = null;
  selectedMethodName.value = "";
  xrefs.value = null;
  typesError.value = "";
  searchError.value = "";
  typeError.value = "";
  methodError.value = "";
  xrefsError.value = "";
  patches.value = [];
  patchesError.value = "";
  resetMethodAux();
}

async function openAssembly(pathOverride?: string): Promise<boolean> {
  const path = (pathOverride ?? pathInput.value).trim();
  if (!path) {
    openError.value = "Enter a local .dll or .exe path first";
    return false;
  }
  if (pathOverride !== undefined) pathInput.value = path;

  openBusy.value = true;
  openError.value = "";
  try {
    if (assemblyId.value) {
      const oldId = assemblyId.value;
      await call("decompiler.close", { assemblyId: oldId }).catch(() => undefined);
      assemblyId.value = null;
      assemblyInfo.value = null;
    }
    const response = await call<DecompilerLoadResponse>("decompiler.load", {
      path,
    });
    assemblyId.value = response.assemblyId;
    assemblyInfo.value = response.info;
    resetAssemblyView();
    await loadTypes(true);
    await loadPatches();
    return true;
  } catch (error) {
    openError.value = errorMessage(error);
    return false;
  } finally {
    openBusy.value = false;
  }
}

async function consumeNavigationRequest(): Promise<void> {
  const request = nav.decompilerRequest;
  if (!request) return;
  nav.decompilerRequest = null;
  await openAssembly(request.path);
  if (assemblyId.value) {
    await decompileMethod(request.methodToken);
  }
}

async function closeAssembly(): Promise<void> {
  const id = assemblyId.value;
  if (!id) return;
  try {
    await call("decompiler.close", { assemblyId: id });
  } catch {
    // ignore close errors
  }
  assemblyId.value = null;
  assemblyInfo.value = null;
  resetAssemblyView();
  openError.value = "";
}

async function loadTypes(reset: boolean): Promise<void> {
  if (!assemblyId.value) return;
  typesBusy.value = true;
  typesError.value = "";
  try {
    const response = await call<DecompilerTypesResponse>("decompiler.types", {
      assemblyId: assemblyId.value,
      filter: typeFilter.value.trim() || undefined,
      offset: reset ? 0 : types.value.length,
      limit: 200,
    });
    types.value = reset ? response.types : [...types.value, ...response.types];
    typeTotal.value = response.total;
    if (reset) {
      selectedType.value = null;
      decompiled.value = null;
      xrefs.value = null;
      resetMethodAux();
    }
  } catch (error) {
    typesError.value = errorMessage(error);
  } finally {
    typesBusy.value = false;
  }
}

async function runSearch(): Promise<void> {
  if (!assemblyId.value) return;
  const query = searchQuery.value.trim();
  if (!query) {
    searchResult.value = null;
    searchError.value = "";
    return;
  }
  searchBusy.value = true;
  searchError.value = "";
  try {
    searchResult.value = await call<DecompilerSearchResponse>(
      "decompiler.search",
      { assemblyId: assemblyId.value, query, limit: 200 },
    );
  } catch (error) {
    searchError.value = errorMessage(error);
  } finally {
    searchBusy.value = false;
  }
}

const quickSearchTerms = ["gold", "money", "health", "damage", "ammo", "speed", "IsAlive", "CanBuy"];

function searchPreset(term: string): void {
  searchQuery.value = term;
  void runSearch();
}

async function selectType(typeToken: string): Promise<void> {
  if (!assemblyId.value) return;
  typeBusy.value = true;
  typeError.value = "";
  try {
    selectedType.value = await call<DecompilerTypeDetail>(
      "decompiler.type",
      { assemblyId: assemblyId.value, typeToken },
    );
    decompiled.value = null;
    selectedMethodName.value = "";
    xrefs.value = null;
    xrefsError.value = "";
    resetMethodAux();
  } catch (error) {
    typeError.value = errorMessage(error);
  } finally {
    typeBusy.value = false;
  }
}

async function decompileMethod(
  methodToken: string,
  methodName?: string,
  preserveEditor = false,
): Promise<void> {
  if (!assemblyId.value) return;
  methodBusy.value = true;
  methodError.value = "";
  xrefs.value = null;
  xrefsError.value = "";
  try {
    decompiled.value = await call<DecompilerDecompileResponse>(
      "decompiler.decompile",
      { assemblyId: assemblyId.value, methodToken },
    );
    selectedMethodName.value = methodName ?? decompiled.value.signature;
    if (!preserveEditor) {
      resetMethodAux();
      editSource.value = decompiled.value.editTemplate;
    }
  } catch (error) {
    methodError.value = errorMessage(error);
  } finally {
    methodBusy.value = false;
  }
}

async function selectSearchMethod(hit: DecompilerMethodSearchHit): Promise<void> {
  await selectType(hit.typeToken);
  await decompileMethod(hit.methodToken, hit.name);
}

async function loadXrefs(): Promise<void> {
  if (!assemblyId.value || !decompiled.value) return;
  xrefsBusy.value = true;
  xrefsError.value = "";
  try {
    xrefs.value = await call<DecompilerXrefsResponse>("decompiler.xrefs", {
      assemblyId: assemblyId.value,
      token: decompiled.value.methodToken,
    });
  } catch (error) {
    xrefsError.value = errorMessage(error);
  } finally {
    xrefsBusy.value = false;
  }
}

async function decompileFromXref(xref: DecompilerXref): Promise<void> {
  await decompileMethod(xref.callerMethodToken, xref.callerMethod);
}

function toggleEditor(): void {
  if (!decompiled.value) return;
  editOpen.value = !editOpen.value;
  if (editOpen.value && !editSource.value.trim()) {
    editSource.value = decompiled.value.editTemplate;
  }
}

async function runPreview(): Promise<void> {
  if (!assemblyId.value || !decompiled.value) return;
  const source = editSource.value;
  if (!source.trim()) {
    patchError.value = "Enter a C# method declaration first";
    return;
  }
  compileBusy.value = true;
  patchError.value = "";
  patchNotice.value = "";
  preview.value = null;
  try {
    preview.value = await call<CompilePreviewResponse>(
      "decompiler.previewCompile",
      {
        assemblyId: assemblyId.value,
        methodToken: decompiled.value.methodToken,
        source,
      },
    );
  } catch (error) {
    patchError.value = errorMessage(error);
  } finally {
    compileBusy.value = false;
  }
}

async function applyPatch(): Promise<void> {
  if (!assemblyId.value || !decompiled.value) return;
  const source = editSource.value;
  if (!source.trim()) {
    patchError.value = "Enter a C# method declaration first";
    return;
  }
  const methodToken = decompiled.value.methodToken;
  const methodName = selectedMethodName.value;
  applyBusy.value = true;
  patchError.value = "";
  patchNotice.value = "";
  preview.value = null;
  try {
    const result = await call<ApplyPatchResponse>("decompiler.applyPatch", {
      assemblyId: assemblyId.value,
      methodToken,
      source,
      note: editNote.value.trim() || undefined,
    });
    preview.value = { success: result.success, diagnostics: result.diagnostics };
    if (!result.success || !result.patch) {
      patchError.value = "Patch was not applied; fix the compile diagnostics first";
      return;
    }
    const patch = result.patch;
    await loadPatches();
    await decompileMethod(methodToken, methodName, true);
    editOpen.value = true;
    if (decompiled.value) editSource.value = decompiled.value.editTemplate;
    editNote.value = "";
    patchNotice.value =
      `Patched ${patch.methodSignature} (${patch.id}). Backup: ${patch.backupPath}. ` +
      "Restart the game to load the patched DLL; already-loaded code in a running process is unchanged";
  } catch (error) {
    patchError.value = errorMessage(error);
  } finally {
    applyBusy.value = false;
  }
}

type SimpleManagedModKind =
  | "true"
  | "false"
  | "zero"
  | "one"
  | "empty"
  | "empty_text"
  | "default"
  | "custom";

async function applySimpleMod(kind: SimpleManagedModKind): Promise<void> {
  if (!decompiled.value || !assemblyId.value) return;
  const header = simpleModHeader.value;
  if (!header) {
    simpleModError.value = "Could not read this method declaration for the simple mod recipes.";
    return;
  }
  const custom = simpleModValue.value.trim();
  if (kind === "custom" && simpleModCustomInvalid.value) {
    simpleModError.value = simpleIsFloating.value
      ? "Enter a decimal number (for example 1.5)."
      : "Enter a whole number (for example 99).";
    return;
  }

  let body: string[];
  let description: string;
  switch (kind) {
    case "true":
      body = ["return true;"];
      description = "always return true";
      break;
    case "false":
      body = ["return false;"];
      description = "always return false";
      break;
    case "zero":
      body = ["return 0;"];
      description = "return 0";
      break;
    case "one":
      body = ["return 1;"];
      description = "return 1";
      break;
    case "empty":
      body = ["// Simple mod: do nothing"];
      description = "do nothing";
      break;
    case "empty_text":
      body = ['return "";'];
      description = "return empty text";
      break;
    case "default":
      body = ["return default;"];
      description = "return the default/empty value";
      break;
    case "custom":
      body = [`return ${custom};`];
      description = `return ${custom}`;
      break;
  }

  simpleModNotice.value = "";
  simpleModError.value = "";
  simpleModBusy.value = kind;
  editSource.value = `${header}\n{\n    ${body.join("\n    ")}\n}`;
  editNote.value = `Simple mod: ${description}`;
  editOpen.value = true;
  preview.value = null;
  patchError.value = "";
  patchNotice.value = "";
  try {
    await applyPatch();
    if (patchError.value) simpleModError.value = patchError.value;
    else if (patchNotice.value) simpleModNotice.value = patchNotice.value;
  } finally {
    simpleModBusy.value = null;
  }
}

type SimpleNativeModKind = "true" | "false" | "custom" | "ret";

async function applySimpleNativeMod(kind: SimpleNativeModKind): Promise<void> {
  if (!nativeSelectedFunction.value || !nativeInfo.value) {
    nativeModError.value = "Open a native binary and select a function first.";
    return;
  }
  const fn = nativeSelectedFunction.value;
  let source: string;
  let description: string;
  let requiredBytes: number;
  switch (kind) {
    case "true":
      source = "mov eax, 1\nret";
      description = "always return true (1)";
      requiredBytes = 6;
      break;
    case "false":
      source = "xor eax, eax\nret";
      description = "always return false / 0";
      requiredBytes = 3;
      break;
    case "ret":
      source = "ret";
      description = "do nothing and return immediately";
      requiredBytes = 1;
      break;
    case "custom": {
      const raw = nativeModValue.value.trim();
      if (nativeModCustomInvalid.value) {
        nativeModError.value = "Enter a whole number between -2147483648 and 4294967295 (for example 99).";
        return;
      }
      source = `mov eax, ${Number(raw)}\nret`;
      description = `always return ${raw}`;
      requiredBytes = 6;
      break;
    }
  }

  if (fn.size < requiredBytes) {
    nativeModError.value =
      `This function is only ${fn.size} byte${fn.size === 1 ? "" : "s"} long; this recipe needs ${requiredBytes} bytes. ` +
      'Try "Do nothing (return immediately)", which only needs 1 byte.';
    return;
  }

  nativeModNotice.value = "";
  nativeModError.value = "";
  nativeModBusy.value = kind;
  try {
    const applied = await call<NativePatchRecord>("native.patch.elf.apply", {
      path: nativeInfo.value.path,
      address: fn.address,
      source,
      assembler: true,
      note: `Simple mod: ${description}`,
    });
    await loadNativePatches();
    nativeModNotice.value =
      `Applied mod "${description}" at ${fn.address} in ${nativeInfo.value.fileName} (${applied.id}). ` +
      'A backup was saved automatically — restart the game to load it, and use "Applied mods for this file" above to revert.';
  } catch (error) {
    nativeModError.value = errorMessage(error);
  } finally {
    nativeModBusy.value = null;
  }
}

async function loadPatches(): Promise<void> {
  if (!assemblyId.value) return;
  patchesBusy.value = true;
  patchesError.value = "";
  try {
    const response = await call<PatchesResponse>("decompiler.patches", {
      assemblyId: assemblyId.value,
    });
    patches.value = response.patches ?? [];
  } catch (error) {
    patchesError.value = errorMessage(error);
  } finally {
    patchesBusy.value = false;
  }
}

async function revertPatch(patch: PatchRecord): Promise<void> {
  revertBusy.value = patch.id;
  patchError.value = "";
  patchNotice.value = "";
  try {
    const response = await call<RevertPatchResponse>(
      "decompiler.revertPatch",
      { patchId: patch.id },
    );
    await loadPatches();
    if (decompiled.value) {
      const token = decompiled.value.methodToken;
      const name = selectedMethodName.value;
      await decompileMethod(token, name, true);
      if (decompiled.value) editSource.value = decompiled.value.editTemplate;
      preview.value = null;
    }
    patchNotice.value = `Reverted patch ${patch.id}; restored ${response.assemblyPath} from backup`;
  } catch (error) {
    patchError.value = errorMessage(error);
  } finally {
    revertBusy.value = null;
  }
}

async function toggleLinkPanel(): Promise<void> {
  linkPanelOpen.value = !linkPanelOpen.value;
  if (linkPanelOpen.value) await loadWatches();
}

async function loadWatches(): Promise<void> {
  watchesBusy.value = true;
  linkError.value = "";
  try {
    const response = await call<WatchResponse>("watch.list");
    watches.value = response.watches ?? [];
  } catch (error) {
    linkError.value = errorMessage(error);
  } finally {
    watchesBusy.value = false;
  }
}

function isLinkedToCurrent(watch: WatchItem): boolean {
  const link = watch.linkedMethod;
  if (!link || !decompiled.value || !assemblyInfo.value) return false;
  return (
    link.methodToken === decompiled.value.methodToken &&
    link.typeName === decompiled.value.declaringType &&
    link.assemblyName === assemblyInfo.value.name
  );
}

async function linkWatch(watch: WatchItem): Promise<void> {
  if (!assemblyInfo.value || !decompiled.value) return;
  linkBusyId.value = watch.id;
  linkError.value = "";
  linkNotice.value = "";
  try {
    const response = await call<WatchResponse>("watch.linkMethod", {
      id: watch.id,
      assemblyName: assemblyInfo.value.name,
      assemblyPath: assemblyInfo.value.path,
      typeName: decompiled.value.declaringType,
      typeToken: decompiled.value.typeToken,
      methodToken: decompiled.value.methodToken,
      signature: decompiled.value.signature,
    });
    watches.value = response.watches ?? watches.value;
    linkNotice.value = `Linked ${watch.address} to ${decompiled.value.signature}`;
  } catch (error) {
    linkError.value = errorMessage(error);
  } finally {
    linkBusyId.value = null;
  }
}

function parsePositivePid(text: string): number | null {
  const parsed = Number(text.trim());
  return Number.isInteger(parsed) && parsed > 0 ? parsed : null;
}

function useDiscoveredPid(target: "patch" | "debug" | "mod"): void {
  if (gameSelectedPid.value === null) return;
  const value = String(gameSelectedPid.value);
  if (target === "patch") patchPid.value = value;
  else if (target === "debug") debugPid.value = value;
  else modInjectPid.value = value;
}

function useSelectedNativeFunctionAddress(): void {
  if (nativeSelectedFunction.value) patchAddress.value = nativeSelectedFunction.value.address;
}

async function loadNativePatches(): Promise<void> {
  try {
    const response = await call<NativePatchListResponse>("native.patch.list", {
      path: nativeInfo.value?.path || peInfo.value?.path || undefined,
    });
    nativePatches.value = response.patches ?? [];
  } catch (error) {
    nativePatchError.value = errorMessage(error);
  }
}

async function assemblePatchPreview(): Promise<void> {
  nativePatchError.value = "";
  patchPreview.value = null;
  try {
    patchPreview.value = await call<NativeAssembleResponse>("native.assemble", {
      source: patchSource.value,
      address: patchAddress.value.trim() || "0",
    });
  } catch (error) {
    nativePatchError.value = errorMessage(error);
  }
}

async function applyNativePatch(): Promise<void> {
  if (!patchAddress.value.trim()) {
    nativePatchError.value = "Enter a patch address (hex)";
    return;
  }
  if (!patchSource.value.trim()) {
    nativePatchError.value = "Enter assembly or hex patch bytes";
    return;
  }
  patchBusy.value = true;
  nativePatchError.value = "";
  nativePatchNotice.value = "";
  try {
    if (patchTarget.value === "process") {
      const pid = parsePositivePid(patchPid.value);
      if (pid === null) throw new Error("Enter a positive process id for a live memory patch.");
      const applied = await call<NativePatchRecord>("native.patch.process.apply", {
        pid,
        address: patchAddress.value.trim(),
        source: patchSource.value,
        assembler: patchAssembler.value,
        note: patchNote.value.trim() || undefined,
      });
      nativePatchNotice.value = `Live process patch ${applied.id} applied to pid ${applied.pid} at ${applied.address}. Revive/revert via the journal below`;
      await loadNativePatches();
    } else if (patchTarget.value === "elf") {
      if (!nativeInfo.value) throw new Error("Open a native ELF binary first.");
      const applied = await call<NativePatchRecord>("native.patch.elf.apply", {
        path: nativeInfo.value.path,
        address: patchAddress.value.trim(),
        source: patchSource.value,
        assembler: patchAssembler.value,
        note: patchNote.value.trim() || undefined,
      });
      const path = nativeInfo.value.path;
      nativePatchNotice.value = `ELF patch ${applied.id} applied to ${applied.address}; backup: ${applied.backupPath}. Reopening analysis`;
      await loadNativePatches();
      await openNativeBinary(path);
      nativePatchNotice.value = `ELF patch ${applied.id} applied to ${applied.address}; backup: ${applied.backupPath}`;
    } else {
      if (!peInfo.value) throw new Error("Open a PE binary first.");
      const applied = await call<NativePatchRecord>("native.patch.pe.apply", {
        path: peInfo.value.path,
        address: patchAddress.value.trim(),
        source: patchSource.value,
        assembler: patchAssembler.value,
        note: patchNote.value.trim() || undefined,
      });
      const path = peInfo.value.path;
      nativePatchNotice.value = `PE patch ${applied.id} applied to ${applied.address}; backup: ${applied.backupPath}. Reopening analysis`;
      await loadNativePatches();
      await openPeBinary(path);
      nativePatchNotice.value = `PE patch ${applied.id} applied to ${applied.address}; backup: ${applied.backupPath}`;
    }
  } catch (error) {
    nativePatchError.value = errorMessage(error);
  } finally {
    patchBusy.value = false;
  }
}

async function revertNativePatch(patch: NativePatchRecord): Promise<void> {
  patchRevertBusy.value = patch.id;
  nativePatchError.value = "";
  nativePatchNotice.value = "";
  try {
    const stage = `native.patch.${patch.target}.revert`;
    const response = await call<NativePatchRevertResponse>(stage, { patchId: patch.id });
    await loadNativePatches();
    if (patch.target === "elf" && nativeInfo.value?.path === patch.filePath) {
      await openNativeBinary(patch.filePath);
    } else if (patch.target === "pe" && peInfo.value?.path === patch.filePath) {
      await openPeBinary(patch.filePath);
    }
    nativePatchNotice.value = `Reverted ${patch.target} patch ${response.patchId}`;
  } catch (error) {
    nativePatchError.value = errorMessage(error);
  } finally {
    patchRevertBusy.value = null;
  }
}

async function debugAttach(): Promise<void> {
  const pid = parsePositivePid(debugPid.value);
  if (pid === null) {
    debugError.value = "Enter a positive process id to attach";
    return;
  }
  debugBusy.value = true;
  debugError.value = "";
  debugNotice.value = "";
  try {
    const response = await call<NativeDebugAttachResponse>("native.debug.attach", { pid });
    debugSessionId.value = response.sessionId;
    debugRegisters.value = response.registers;
    debugStop.value = null;
    debugNotice.value = `Attached to pid ${response.pid}. Process is stopped; set breakpoints/watchpoints then Continue or Step`;
  } catch (error) {
    debugError.value = errorMessage(error);
  } finally {
    debugBusy.value = false;
  }
}

async function debugDetach(): Promise<void> {
  const id = debugSessionId.value;
  if (!id) return;
  debugBusy.value = true;
  debugError.value = "";
  try {
    await call("native.debug.detach", { sessionId: id });
    debugNotice.value = `Detached from ${id}; process resumed`;
    debugSessionId.value = null;
    debugRegisters.value = null;
    debugStop.value = null;
  } catch (error) {
    debugError.value = errorMessage(error);
  } finally {
    debugBusy.value = false;
  }
}

async function runDebugAction(action: "setBreakpoint" | "removeBreakpoint" | "setWatchpoint" | "removeWatchpoint" | "continue" | "step" | "wait"): Promise<void> {
  const id = debugSessionId.value;
  if (!id) {
    debugError.value = "Attach to a process first";
    return;
  }
  debugBusy.value = true;
  debugError.value = "";
  try {
    if (action === "setBreakpoint" || action === "removeBreakpoint") {
      if (!debugBreakpointAddress.value.trim()) throw new Error("Enter a breakpoint address.");
      const response = await call<Record<string, unknown>>(`native.debug.${action}`, {
        sessionId: id,
        address: debugBreakpointAddress.value.trim(),
      });
      debugNotice.value = action === "setBreakpoint"
        ? `Breakpoint set at ${debugBreakpointAddress.value}`
        : `Breakpoint removed (${String(response.removed ?? false)})`;
    } else if (action === "setWatchpoint") {
      if (!debugWatchpointAddress.value.trim()) throw new Error("Enter a watchpoint address.");
      await call(`native.debug.setWatchpoint`, {
        sessionId: id,
        address: debugWatchpointAddress.value.trim(),
        length: debugWatchLength.value,
      });
      debugNotice.value = `Hardware write watchpoint set at ${debugWatchpointAddress.value} (${debugWatchLength.value} bytes)`;
    } else if (action === "removeWatchpoint") {
      await call(`native.debug.removeWatchpoint`, { sessionId: id });
      debugNotice.value = "Watchpoint removed";
    } else {
      const response = await call<NativeDebugStopResponse>(`native.debug.${action}`, {
        sessionId: id,
        timeoutMs: Math.max(0, Math.min(30000, Math.round(debugTimeoutMs.value))),
      });
      debugStop.value = response;
      if (response.registers) debugRegisters.value = response.registers;
      debugNotice.value = response.running
        ? `Still running (wait ${debugTimeoutMs.value} ms timed out); call Wait or Continue again`
        : `Stop: ${response.reason}${response.breakpointAddress ? ` at ${response.breakpointAddress}` : ""}${response.watchpointAddress ? ` watchpoint ${response.watchpointAddress}` : ""}${response.signal ? ` signal=${response.signal}` : ""}`;
    }
  } catch (error) {
    debugError.value = errorMessage(error);
  } finally {
    debugBusy.value = false;
  }
}

async function compileMod(): Promise<void> {
  if (!modSource.value.trim()) {
    modError.value = "Write some C source for the mod module first";
    return;
  }
  modBusy.value = true;
  modError.value = "";
  modNotice.value = "";
  modResult.value = null;
  try {
    const response = await call<ModCompileResponse>("mod.compile", {
      source: modSource.value,
      name: modName.value.trim() || undefined,
      extraFlags: modExtraFlags.value.trim() || undefined,
    });
    modResult.value = response;
    if (response.success) {
      modInjectPath.value = response.path;
      modNotice.value = `Compiled ${response.name}.so (${formatFileSize(response.sizeBytes)}) with ${response.compiler}`;
    } else {
      modError.value = `Compile failed (exit ${response.exitCode}): ${response.diagnostics}`;
    }
  } catch (error) {
    modError.value = errorMessage(error);
  } finally {
    modBusy.value = false;
  }
}

async function injectMod(): Promise<void> {
  const pid = parsePositivePid(modInjectPid.value);
  if (pid === null) {
    modError.value = "Enter a positive process id for injection";
    return;
  }
  const path = modInjectPath.value.trim() || modResult.value?.path || "";
  if (!path) {
    modError.value = "Compile a mod or enter a .so path first";
    return;
  }
  modBusy.value = true;
  modError.value = "";
  modNotice.value = "";
  try {
    const response = await call<ModInjectResponse>("mod.inject", { pid, path });
    modNotice.value = `Injected ${response.libraryPath} into pid ${response.pid} (dlopen handle ${response.handle})`;
  } catch (error) {
    modError.value = errorMessage(error);
  } finally {
    modBusy.value = false;
  }
}

function resetPeView(): void {
  peInfo.value = null;
}

async function openPeBinary(pathOverride?: string): Promise<boolean> {
  const path = (pathOverride ?? pePathInput.value).trim();
  if (!path) {
    peError.value = "Enter a local PE .exe/.dll path first";
    return false;
  }
  pePathInput.value = path;
  peBusy.value = true;
  peError.value = "";
  try {
    if (peId.value) {
      const oldId = peId.value;
      await call("pe.close", { peId: oldId }).catch(() => undefined);
      peId.value = null;
      resetPeView();
    }
    const response = await call<PeLoadResponse>("pe.load", { path });
    peId.value = response.peId;
    peInfo.value = response.info;
    pePathInput.value = response.info.path;
    patchTarget.value = "pe";
    await loadNativePatches();
    return true;
  } catch (error) {
    peError.value = errorMessage(error);
    return false;
  } finally {
    peBusy.value = false;
  }
}

async function openGameFile(pathOverride?: string): Promise<void> {
  const path = (pathOverride ?? pathInput.value).trim();
  if (!path) {
    openError.value = "Enter a game file path first";
    return;
  }
  if (busy.value) return;
  pathInput.value = path;
  openError.value = "";
  nativeError.value = "";
  peError.value = "";

  const lower = path.toLowerCase();
  const attempts: Array<{ kind: string; run: () => Promise<boolean>; error: () => string }> = [];
  if (lower.endsWith(".so") || lower.includes(".so.")) {
    attempts.push({ kind: "native ELF", run: () => openNativeBinary(path), error: () => nativeError.value });
  } else if (lower.endsWith(".dll") || lower.endsWith(".exe")) {
    attempts.push({ kind: ".NET assembly", run: () => openAssembly(path), error: () => openError.value });
    attempts.push({ kind: "PE file", run: () => openPeBinary(path), error: () => peError.value });
  } else {
    attempts.push({ kind: ".NET assembly", run: () => openAssembly(path), error: () => openError.value });
    attempts.push({ kind: "native ELF", run: () => openNativeBinary(path), error: () => nativeError.value });
    attempts.push({ kind: "PE file", run: () => openPeBinary(path), error: () => peError.value });
  }

  const failures: string[] = [];
  for (const attempt of attempts) {
    const ok = await attempt.run();
    if (ok) {
      openError.value = "";
      nativeError.value = "";
      peError.value = "";
      return;
    }
    const message = attempt.error();
    if (message && !failures.includes(`${attempt.kind}: ${message}`)) {
      failures.push(`${attempt.kind}: ${message}`);
    }
  }
  openError.value = `Could not open "${path}". ${failures.join(" · ")}`;
}

async function closePeBinary(): Promise<void> {
  const id = peId.value;
  if (!id) return;
  try {
    await call("pe.close", { peId: id });
  } catch {
    // ignore
  }
  peId.value = null;
  resetPeView();
  peError.value = "";
}

function copySelectedPseudo(): void {
  const fn = nativeSelectedFunction.value;
  if (!fn) return;
  nativeDetailNotice.value = "";
  nativeDetailError.value = "";
  try {
    void navigator.clipboard.writeText(fn.pseudoC)
      .then(() => { nativeDetailNotice.value = "Copied pseudo-C to clipboard."; })
      .catch((error) => { nativeDetailError.value = errorMessage(error); });
  } catch (error) {
    nativeDetailError.value = errorMessage(error);
  }
}

function downloadSelectedNative(): void {
  const fn = nativeSelectedFunction.value;
  if (!fn) return;
  const baseName = `${nativeInfo.value?.fileName || "native"}_${nativeSelectedName.value || fn.name}`.replace(/[^a-zA-Z0-9_.-]/g, "_");
  const content = `// ${fn.name} @ ${fn.address}\n// pseudo-C\n${fn.pseudoC}\n\n// assembly\n${fn.assembly}\n`;
  const blob = new Blob([content], { type: "text/plain;charset=utf-8" });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = baseName + ".txt";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
  nativeDetailNotice.value = `Downloaded ${baseName}.txt`;
  nativeDetailError.value = "";
}

function useSelectedNativeBreakpoint(): void {
  if (nativeSelectedFunction.value)
    debugBreakpointAddress.value = nativeSelectedFunction.value.address;
}

function formatMethodLabel(method: ManagedMethodInfo): string {
  return `${method.token}  ·  ${method.signature}`;
}

onMounted(() => {
  void consumeNavigationRequest();
  void loadGameProcesses();
  void loadNativePatches();
  gameRefreshTimer = window.setInterval(() => {
    if (
      nav.activeView === "decompiler" &&
      !busy.value &&
      document.visibilityState === "visible"
    ) {
      void loadGameProcesses(true);
    }
  }, 5000);
});

watch(
  () => nav.decompilerRequest?.id ?? null,
  () => {
    void consumeNavigationRequest();
  },
);

// Selecting a running game discovers its binaries automatically; no second click needed.
watch(gameSelectedPid, (pid, oldPid) => {
  if (discoverTimer !== null) {
    window.clearTimeout(discoverTimer);
    discoverTimer = null;
  }
  if (pid === null) {
    discovery.value = null;
    discoverError.value = "";
    return;
  }
  if (
    nav.activeView === "decompiler" &&
    pid !== oldPid &&
    discovery.value?.pid !== pid
  ) {
    const targetPid = pid;
    discoverTimer = window.setTimeout(() => {
      discoverTimer = null;
      if (gameSelectedPid.value === targetPid) void discoverGame(targetPid);
    }, 200);
  }
});

watch(
  () => nav.activeView,
  (view) => {
    if (
      view === "decompiler" &&
      gameSelectedPid.value !== null &&
      discovery.value?.pid !== gameSelectedPid.value &&
      !discoverBusy.value
    ) {
      void discoverGame();
    }
  },
);

onBeforeUnmount(() => {
  if (gameRefreshTimer !== null) {
    window.clearInterval(gameRefreshTimer);
    gameRefreshTimer = null;
  }
  if (discoverTimer !== null) {
    window.clearTimeout(discoverTimer);
    discoverTimer = null;
  }
  if (assemblyId.value) {
    void call("decompiler.close", { assemblyId: assemblyId.value }).catch(
      () => undefined,
    );
  }
  if (nativeId.value) {
    void call("native.close", { binaryId: nativeId.value }).catch(() => undefined);
  }
  if (peId.value) {
    void call("pe.close", { peId: peId.value }).catch(() => undefined);
  }
  if (debugSessionId.value) {
    void call("native.debug.detach", { sessionId: debugSessionId.value }).catch(() => undefined);
  }
});
</script>

<template>
  <section class="decompiler">
    <header class="view-intro">
      <h2>Game code explorer</h2>
      <p class="lede">
        Pick the running game to automatically find its code files, then open
        the recommended one in a single click. You can also open any game file
        directly — GameBench detects .NET assemblies, native ELF and Windows PE
        automatically. Search for a class or method to read its pseudo-code, or
        edit and patch with automatic backups.
      </p>
    </header>

    <article class="card assembly-card">
      <div class="game-source">
        <div class="game-source-head">
          <div>
            <h3>Open from a running game</h3>
            <p class="muted game-source-lede">
              Choose the game below. GameBench automatically looks for its
              executable, game folder, C# assemblies and native runtime files,
              then highlights the best file to open.
            </p>
          </div>
          <button
            class="ghost small"
            :disabled="busy || gameProcessesBusy"
            @click="loadGameProcesses()"
          >
            {{ gameProcessesBusy ? "Loading…" : "Refresh processes" }}
          </button>
        </div>

        <div class="game-process-row">
          <div class="grow">
            <label class="field" for="decompiler-process-filter">Process filter</label>
            <input
              id="decompiler-process-filter"
              v-model="gameProcessFilter"
              type="text"
              placeholder="game name, pid or executable"
              :disabled="busy"
              spellcheck="false"
            />
          </div>
          <div class="game-process-select">
            <label class="field" for="decompiler-process-select">Game process</label>
            <select id="decompiler-process-select" v-model="gameSelectedPid" :disabled="busy">
              <option
                v-for="proc in gameVisibleProcesses"
                :key="proc.pid"
                :value="proc.pid"
                :title="proc.cmdline || proc.name"
              >
                {{ gameProcessLabel(proc) }}
              </option>
            </select>
          </div>
          <button
            class="primary"
            :disabled="busy || gameSelectedPid === null"
            @click="discoverGame()"
          >
            {{ discoverBusy ? "Scanning game files…" : "Find game binaries" }}
          </button>
        </div>
        <label class="toggle-row">
          <input v-model="gameShowLaunchers" type="checkbox" />
          <span>
            Show launcher helpers
            <span v-if="gameHiddenLauncherCount" class="muted">
              ({{ gameHiddenLauncherCount }} hidden — Steam reaper, pressure-vessel, …)
            </span>
          </span>
        </label>
        <p v-if="gameProcessError" class="error">{{ gameProcessError }}</p>
        <p v-if="discoverError" class="error">{{ discoverError }}</p>

        <div v-if="discovery" class="discovery-box">
          <div class="discovery-summary">
            <div>
              <strong>{{ discovery.displayName }}</strong>
              <span class="muted"> · pid {{ discovery.pid }} · {{ discovery.kind }}</span>
            </div>
            <div class="muted mono discovery-path">
              exe: {{ discovery.executable || "(unknown)" }}
            </div>
            <div v-if="discovery.gameDirectory" class="muted mono discovery-path">
              game folder: {{ discovery.gameDirectory }}
            </div>
            <div v-if="discovery.managedDirectory" class="muted mono discovery-path">
              managed folder: {{ discovery.managedDirectory }}
            </div>
          </div>
          <p v-if="discovery.il2cppLikely" class="warn-banner">
            <strong>Unity IL2CPP / native runtime detected.</strong>
            This game has no managed <code>Managed/*.dll</code> folder and uses
            <code>GameAssembly.so</code> + <code>il2cpp_data</code>. Open native
            ELF candidates below for function, CFG, assembly and pseudo-C
            analysis.
          </p>
          <p v-else-if="discovery.managedCount === 0" class="muted hint">
            No managed .NET assemblies were found for this process. If this is a
            Mono/Unity game, make sure it has finished loading and check that its
            <code>*_Data/Managed</code> folder is readable; native files are listed
            below.
          </p>
          <div v-if="recommendedCandidate" class="recommended-row">
            <button
              class="primary"
              :disabled="busy"
              @click="openRecommendedCandidate"
            >
              {{ recommendedActionLabel(recommendedCandidate) }}:
              {{ recommendedCandidate.name }}
            </button>
            <span class="muted">
              Best match for this game. You can also open any other file below.
            </span>
          </div>
          <div v-if="discovery.candidates.length" class="candidate-list">
            <div
              v-for="candidate in discovery.candidates"
              :key="candidate.path"
              class="candidate-row"
              :class="{ recommended: recommendedCandidate?.path === candidate.path }"
            >
              <span
                class="chip"
                :class="candidate.isManaged ? 'chip-ok' : 'chip-warn'"
              >
                {{ candidate.isManaged ? "C# / .NET assembly" : "native compiled" }}
              </span>
              <div class="candidate-main">
                <div class="mono candidate-name">{{ candidate.name }}</div>
                <div class="muted candidate-meta">
                  {{ candidate.source }} · {{ formatFileSize(candidate.sizeBytes) }}
                  <template v-if="candidate.relativePath"> · {{ candidate.relativePath }}</template>
                </div>
                <div class="muted mono candidate-path">{{ candidate.path }}</div>
              </div>
              <button
                v-if="candidate.isManaged"
                class="small primary"
                :disabled="busy"
                @click="openDiscoveredBinary(candidate)"
              >
                Open .NET
              </button>
              <button
                v-else-if="candidate.isElf"
                class="small primary"
                :disabled="busy"
                @click="openDiscoveredBinary(candidate)"
              >
                Open ELF
              </button>
              <button
                v-else-if="candidate.isPe"
                class="small primary"
                :disabled="busy"
                @click="openDiscoveredBinary(candidate)"
              >
                Open PE
              </button>
              <button
                v-else
                class="small ghost"
                disabled
                title="Supported formats: .NET PE assemblies, native ELF x86-64, PE32+ x86-64 analysis"
              >
                Unsupported format
              </button>
            </div>
          </div>
          <p v-else class="muted">No DLL, EXE or native runtime candidates found.</p>
        </div>
      </div>

      <p class="muted hint manual-hint">
        Or open a game file manually — GameBench detects .NET assembly, native
        ELF or Windows PE automatically:
      </p>
      <div class="open-row">
        <div class="grow">
          <label class="field" for="assembly-path">Game file path</label>
          <input
            id="assembly-path"
            v-model="pathInput"
            type="text"
            placeholder="/path/to/Assembly-CSharp.dll, GameAssembly.so or Game.exe"
            :disabled="busy"
            spellcheck="false"
            @keyup.enter="openGameFile()"
          />
        </div>
        <button class="primary" :disabled="busy" @click="openGameFile()">
          {{ openBusy || nativeBusy || peBusy ? "Opening…" : "Open file" }}
        </button>
        <button
          v-if="assemblyId"
          class="ghost danger"
          :disabled="busy"
          @click="closeAssembly"
        >
          Close
        </button>
      </div>
      <p v-if="openError" class="error">{{ openError }}</p>

      <div v-if="assemblyInfo" class="assembly-info">
        <div>
          <span class="label">Assembly</span>
          <span class="mono">{{ assemblyInfo.name }} {{ assemblyInfo.version }}</span>
        </div>
        <div>
          <span class="label">Module</span>
          <span class="mono">{{ assemblyInfo.moduleName }}</span>
        </div>
        <div>
          <span class="label">Symbols</span>
          <span>{{ assemblyInfo.typeCount }} types · {{ assemblyInfo.methodCount }} methods · {{ assemblyInfo.fieldCount }} fields</span>
        </div>
        <div>
          <span class="label">Path</span>
          <span class="mono path-text">{{ assemblyInfo.path }}</span>
        </div>
      </div>

      <template v-if="assemblyId">
        <div class="search-row">
          <div class="grow">
            <label class="field" for="decompiler-search">Search types / methods</label>
            <input
              id="decompiler-search"
              v-model="searchQuery"
              type="text"
              placeholder="e.g. Player, Add, TakeDamage"
              :disabled="busy"
              spellcheck="false"
              @keyup.enter="runSearch"
            />
          </div>
          <button class="primary" :disabled="busy" @click="runSearch">
            {{ searchBusy ? "Searching…" : "Search" }}
          </button>
          <button
            v-if="searchResult"
            class="ghost"
            :disabled="busy"
            @click="searchResult = null"
          >
            Clear search
          </button>
        </div>
        <div class="quick-search-row">
          <span class="muted">Try common game method names:</span>
          <button
            v-for="term in quickSearchTerms"
            :key="term"
            class="small ghost"
            :disabled="busy"
            @click="searchPreset(term)"
          >
            {{ term }}
          </button>
        </div>
        <p class="muted hint">
          For Unity C# (Mono) games, search for a method such as <code>GetGold</code>,
          <code>IsAlive</code> or <code>TakeDamage</code>, open it, then use the
          <strong>Simple mod</strong> recipes. For Unity IL2CPP games (for example
          Megabonk), use the Memory scanner's <strong>Lock value</strong> instead.
        </p>
        <p v-if="searchError" class="error">{{ searchError }}</p>
        <p v-if="searchResult" class="muted search-summary">
          {{ searchResult.types.length }} type match{{ searchResult.types.length === 1 ? "" : "es" }}
          · {{ searchResult.methods.length }} method match{{ searchResult.methods.length === 1 ? "" : "es" }}
        </p>
      </template>
    </article>

    <article v-if="nativeId && nativeInfo" class="card native-loader-card">
      <div class="card-head">
        <div>
          <h3>Native ELF workbench</h3>
          <p class="muted native-lede">
            Native x86-64 executable or shared object. Browse recovered
            functions, pseudo-C, CFG, callers and strings below; unsupported
            instructions are annotated in the assembly listing.
          </p>
        </div>
        <button class="ghost danger" :disabled="busy" @click="closeNativeBinary">
          Close
        </button>
      </div>
      <p v-if="nativeError" class="error">{{ nativeError }}</p>
      <div class="assembly-info native-info">
        <div>
          <span class="label">Binary</span>
          <span class="mono">{{ nativeInfo.fileName }} · {{ nativeInfo.elfType }} · {{ nativeInfo.machine }}</span>
        </div>
        <div>
          <span class="label">Entry</span>
          <span class="mono">{{ nativeInfo.entryPoint }}</span>
        </div>
        <div>
          <span class="label">Image</span>
          <span>{{ nativeInfo.sectionCount }} sections · {{ nativeInfo.segmentCount }} segments · {{ nativeInfo.symbolCount }} symbols · {{ nativeInfo.relocationCount }} relocations</span>
        </div>
        <div>
          <span class="label">Analysis</span>
          <span>{{ nativeInfo.functionCount }} functions ({{ nativeInfo.analyzedFunctionCount }} analyzed{{ nativeInfo.functionListTruncated ? ", capped" : "" }}) · {{ nativeInfo.stringCount }} strings</span>
        </div>
        <div>
          <span class="label">Imports</span>
          <span class="import-chips">
            <span v-for="imp in nativeInfo.imports" :key="imp.name" class="mono field-chip">
              {{ imp.name }}<template v-if="imp.stubAddress"> @ {{ imp.stubAddress }}</template>
            </span>
          </span>
        </div>
        <div>
          <span class="label">Path</span>
          <span class="mono path-text">{{ nativeInfo.path }}</span>
        </div>
      </div>
    </article>

    <article v-if="peId && peInfo" class="card native-loader-card pe-card">
      <div class="card-head">
        <div>
          <h3>PE analysis &amp; patching</h3>
          <p class="muted native-lede">
            Windows PE32+ x86-64 executable or DLL. Shows image layout, imports,
            exports, strings and entry instructions; patches use VA-to-file
            mapping with backups and a journal.
          </p>
        </div>
        <button class="ghost danger" :disabled="busy" @click="closePeBinary">
          Close
        </button>
      </div>
      <p v-if="peError" class="error">{{ peError }}</p>
      <div class="assembly-info native-info">
        <div>
          <span class="label">Binary</span>
          <span class="mono">{{ peInfo.fileName }} · {{ peInfo.format }} · {{ peInfo.machine }} · {{ formatFileSize(peInfo.fileSize) }}</span>
        </div>
        <div>
          <span class="label">Image</span>
          <span class="mono">base {{ peInfo.imageBase }} · entry VA {{ peInfo.entryPointVa }} (RVA {{ peInfo.entryPointRva }})</span>
        </div>
        <div>
          <span class="label">Tables</span>
          <span>{{ peInfo.sectionCount }} sections · {{ peInfo.importCount }} imports · {{ peInfo.exportCount }} exports · {{ peInfo.stringCount }} strings</span>
        </div>
        <div v-if="peInfo.exports.length">
          <span class="label">Exports</span>
          <span class="import-chips">
            <span v-for="exp in peInfo.exports.slice(0, 24)" :key="exp.va + exp.name" class="mono field-chip">
              {{ exp.name }} @ {{ exp.va }}
            </span>
          </span>
        </div>
        <div v-if="peInfo.imports.length">
          <span class="label">Imports</span>
          <span class="import-chips">
            <span v-for="(imp, idx) in peInfo.imports.slice(0, 32)" :key="imp.dll + imp.name + idx" class="mono field-chip">
              {{ imp.dll }}!{{ imp.name }}
            </span>
          </span>
        </div>
        <div>
          <span class="label">Sections</span>
          <span class="import-chips">
            <span v-for="sec in peInfo.sections" :key="sec.name" class="mono field-chip">
              {{ sec.name }} @ RVA {{ sec.virtualAddress }}{{ sec.executable ? " (X)" : "" }}{{ sec.writable ? " (W)" : "" }}
            </span>
          </span>
        </div>
        <div class="mono path-text">{{ peInfo.path }}</div>
      </div>
      <div v-if="peInfo" class="pane">
        <h4>Entry point decoded ({{ peInfo.entryInstructions.length }} instructions)</h4>
        <div class="il-wrap">
          <table class="il-table">
            <thead><tr><th>Address</th><th>Bytes</th><th>Instruction</th></tr></thead>
            <tbody>
              <tr v-for="ins in peInfo.entryInstructions" :key="ins.address" :class="{ 'native-unsupported-row': ins.unsupported }">
                <td class="mono">{{ ins.address }}</td>
                <td class="mono">{{ ins.bytes }}</td>
                <td class="mono">{{ ins.text }}</td>
              </tr>
            </tbody>
          </table>
        </div>
      </div>
      <div v-if="peInfo && peInfo.strings.length" class="pane">
        <h4>Strings (first {{ Math.min(peInfo.strings.length, 64) }} of {{ peInfo.stringCount }})</h4>
        <ul class="native-strings-list">
          <li v-for="(item, idx) in peInfo.strings.slice(0, 64)" :key="idx">
            <span class="mono muted">{{ item.va }}</span>
            <span class="mono native-string-value">{{ item.value }}</span>
          </li>
        </ul>
      </div>
    </article>

    <div v-if="nativeId && nativeInfo" class="workbench native-workbench">
      <article v-if="activeNativeFilePatches.length" class="card applied-mods-card">
        <div class="card-head">
          <h3>Applied mods for this file ({{ activeNativeFilePatches.length }})</h3>
          <button class="ghost small" :disabled="busy" @click="loadNativePatches">
            Refresh
          </button>
        </div>
        <p class="muted hint">
          Every mod keeps a backup of the original file. Revert verifies that
          the file still matches the patch before restoring it; restart the game
          after reverting or applying. Revert newer mods first.
        </p>
        <ul class="patch-list applied-mod-list">
          <li v-for="patch in activeNativeFilePatches" :key="patch.id">
            <div class="patch-main">
              <div>
                <span class="chip chip-warn">active</span>
                <span class="mono patch-signature">{{ patch.address }}</span>
              </div>
              <div class="muted patch-meta">
                {{ patch.note || "Native patch" }} · {{ patch.id }} · {{ patch.appliedAtUtc }}
              </div>
              <div class="muted mono patch-backup">
                {{ patch.originalBytesHex }} → {{ patch.patchedBytesHex }}
              </div>
            </div>
            <button
              class="small ghost danger"
              :disabled="busy"
              @click="revertNativePatch(patch)"
            >
              {{ patchRevertBusy === patch.id ? "Reverting…" : "Revert mod" }}
            </button>
          </li>
        </ul>
      </article>

      <article class="card browser-card">
        <div class="card-head">
          <h3>Native functions</h3>
          <button class="ghost small" :disabled="busy" @click="loadNativeFunctions(true)">
            Refresh
          </button>
        </div>
        <div class="filter-row">
          <input
            v-model="nativeFunctionFilter"
            type="text"
            placeholder="Filter by name or address"
            :disabled="busy"
            spellcheck="false"
            @keyup.enter="loadNativeFunctions(true)"
          />
          <button class="ghost small" :disabled="busy" @click="loadNativeFunctions(true)">
            Filter
          </button>
        </div>
        <p v-if="nativeFunctionsError" class="error">{{ nativeFunctionsError }}</p>
        <div class="item-list native-function-list">
          <button
            v-for="fn in nativeFunctions"
            :key="fn.address"
            class="list-item"
            :class="{ active: nativeSelectedFunction?.address === fn.address }"
            :disabled="busy"
            @click="selectNativeFunction(fn)"
          >
            <span class="item-main mono">{{ fn.address }} · {{ fn.name }}</span>
            <span class="item-meta">
              {{ fn.source }}<template v-if="fn.isExported"> · exported</template> · {{ fn.size }} bytes
            </span>
          </button>
        </div>
        <p v-if="!nativeFunctions.length && !nativeFunctionsBusy" class="muted">
          No native functions matched.
        </p>
        <div v-if="nativeFunctions.length < nativeFunctionTotal" class="actions">
          <button class="ghost" :disabled="busy" @click="loadNativeFunctions(false)">
            Load more ({{ nativeFunctionTotal - nativeFunctions.length }} left)
          </button>
        </div>
      </article>

      <article class="card detail-card native-detail-card">
        <p v-if="nativeFunctionError" class="error">{{ nativeFunctionError }}</p>
        <p v-else-if="nativeFunctionBusy" class="muted">Lifting native function…</p>
        <template v-else-if="nativeSelectedFunction">
          <div class="output-head">
            <div>
              <h3>{{ nativeSelectedName || nativeSelectedFunction.name }}</h3>
              <p class="muted mono">
                {{ nativeSelectedFunction.address }} · {{ nativeSelectedFunction.size }} bytes ·
                {{ nativeSelectedFunction.source }}<template v-if="nativeSelectedFunction.isExported"> · exported</template>
              </p>
            </div>
            <div class="output-actions">
              <span
                class="chip"
                :class="nativeSelectedFunction.fullySupported ? 'chip-ok' : 'chip-warn'"
              >
                {{ nativeSelectedFunction.fullySupported ? "supported subset" : `${nativeSelectedFunction.unsupportedCount} approximated` }}
              </span>
              <button class="ghost small" :disabled="busy" @click="copySelectedPseudo">
                Copy pseudo-C
              </button>
              <button class="ghost small" :disabled="busy" @click="downloadSelectedNative">
                Download report
              </button>
            </div>
          </div>
          <p v-if="nativeDetailNotice" class="ok notice">{{ nativeDetailNotice }}</p>
          <p v-if="nativeDetailError" class="error">{{ nativeDetailError }}</p>
          <div class="pane simple-mod-pane">
            <h4>Make a simple mod for this function</h4>
            <p class="muted hint">
              No assembly needed: choose what this function should do and
              GameBench patches <code>{{ nativeInfo?.fileName }}</code> on disk
              with an automatic backup. Restart the game to load the change, and
              revert it any time from <strong>Applied mods for this file</strong>.
              Best for checks/whole-number functions; floating-point or complex
              return values may not behave as expected.
            </p>
            <div class="simple-mod-buttons">
              <button
                class="small primary"
                :disabled="busy || nativeSelectedSize < 6 || nativeModBusy !== null"
                @click="applySimpleNativeMod('true')"
              >
                {{ nativeModBusy === "true" ? "Applying…" : "Always return true (1)" }}
              </button>
              <button
                class="small ghost"
                :disabled="busy || nativeSelectedSize < 3 || nativeModBusy !== null"
                @click="applySimpleNativeMod('false')"
              >
                {{ nativeModBusy === "false" ? "Applying…" : "Always return false / 0" }}
              </button>
              <button
                class="small ghost"
                :disabled="busy || nativeSelectedSize < 1 || nativeModBusy !== null"
                @click="applySimpleNativeMod('ret')"
              >
                {{ nativeModBusy === "ret" ? "Applying…" : "Do nothing (return immediately)" }}
              </button>
            </div>
            <div class="simple-mod-custom">
              <input
                v-model="nativeModValue"
                type="text"
                placeholder="Return a whole number, e.g. 99"
                :disabled="busy || nativeModBusy !== null"
                spellcheck="false"
                @keyup.enter="applySimpleNativeMod('custom')"
              />
              <button
                class="small ghost"
                :disabled="busy || nativeSelectedSize < 6 || nativeModCustomInvalid || nativeModBusy !== null"
                @click="applySimpleNativeMod('custom')"
              >
                {{ nativeModBusy === "custom" ? "Applying…" : "Return this number" }}
              </button>
            </div>
            <p v-if="nativeSelectedSize < 6" class="muted hint">
              This function is {{ nativeSelectedSize }} byte{{ nativeSelectedSize === 1 ? "" : "s" }} long;
              the value recipes need 6 bytes, but “Do nothing” needs only 1 byte.
            </p>
            <p v-if="nativeModNotice" class="ok notice">{{ nativeModNotice }}</p>
            <p v-if="nativeModError" class="error">{{ nativeModError }}</p>
          </div>
          <div class="pane">
            <h4>Pseudo-C (best effort)</h4>
            <pre class="code-block">{{ nativeSelectedFunction.pseudoC }}</pre>
            <p class="muted hint">
              Deterministic subset lifter: unsupported x86-64 instructions are
              emitted as explicit comments and counted. Optimized/game code may
              need the assembly listing; this is not a recompiler.
            </p>
          </div>
          <div
            v-if="nativeSelectedFunction.calls.length || nativeSelectedFunction.stringsReferenced.length"
            class="pane"
          >
            <h4>Calls &amp; strings</h4>
            <p v-if="nativeSelectedFunction.calls.length" class="muted native-meta-line">
              Calls: <span class="mono">{{ nativeSelectedFunction.calls.join(", ") }}</span>
            </p>
            <p v-if="nativeSelectedFunction.stringsReferenced.length" class="muted native-meta-line">
              Strings: <span class="mono">{{ nativeSelectedFunction.stringsReferenced.join(" | ") }}</span>
            </p>
          </div>
          <div
            v-if="nativeSelectedFunction.callers.length || nativeSelectedFunction.references.length"
            class="pane"
          >
            <h4>Xrefs</h4>
            <p v-if="nativeSelectedFunction.callers.length" class="muted native-meta-line">
              Callers:
              <span v-for="caller in nativeSelectedFunction.callers" :key="`${caller.fromAddress}-${caller.kind}`" class="mono native-ref-chip">
                {{ caller.fromFunction }} @ {{ caller.fromAddress }}
              </span>
            </p>
            <p v-if="nativeSelectedFunction.references.length" class="muted native-meta-line">
              References:
              <span v-for="(ref, index) in nativeSelectedFunction.references" :key="`${ref.fromAddress}-${ref.kind}-${index}`" class="mono native-ref-chip">
                {{ ref.kind }} → {{ ref.targetLabel }}
              </span>
            </p>
          </div>
          <div class="pane">
            <h4>CFG ({{ nativeSelectedFunction.blocks.length }} blocks)</h4>
            <ul class="xref-list native-block-list">
              <li v-for="block in nativeSelectedFunction.blocks" :key="block.start">
                <span class="mono">L_{{ block.start }}</span>
                → <span class="mono">{{ block.successors.join(", ") || (block.isReturn ? "return" : "—") }}</span>
                <span class="muted">
                  {{ block.instructionCount }} instr<template v-if="block.hasUnsupported"> · unsupported</template>
                </span>
              </li>
            </ul>
          </div>
        </template>
        <p v-else class="muted empty">
          Select a native function to see its pseudo-C, CFG, xrefs and assembly.
        </p>
      </article>

      <article class="card output-card native-output-card">
        <template v-if="nativeSelectedFunction">
          <div class="pane">
            <h4>Assembly ({{ nativeSelectedFunction.instructions.length }} instructions)</h4>
            <div class="il-wrap">
              <table class="il-table">
                <thead>
                  <tr><th>Address</th><th>Bytes</th><th>Instruction</th><th>Note</th></tr>
                </thead>
                <tbody>
                  <tr
                    v-for="instruction in nativeSelectedFunction.instructions"
                    :key="instruction.address"
                    :class="{ 'native-unsupported-row': instruction.unsupported }"
                  >
                    <td class="mono">{{ instruction.address }}</td>
                    <td class="mono">{{ instruction.bytes }}</td>
                    <td class="mono">{{ instruction.text }}</td>
                    <td class="muted">{{ instruction.annotation || "" }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </div>
        </template>
        <p v-else class="muted empty">
          Assembly listing appears once a native function is selected.
        </p>
      </article>

      <article class="card output-card native-strings-card">
        <div class="card-head">
          <h3>Native strings ({{ nativeStringTotal }})</h3>
          <button class="ghost small" :disabled="busy" @click="loadNativeStrings(true)">
            Refresh
          </button>
        </div>
        <div class="filter-row">
          <input
            v-model="nativeStringFilter"
            type="text"
            placeholder="Filter strings"
            :disabled="busy"
            spellcheck="false"
            @keyup.enter="loadNativeStrings(true)"
          />
          <button class="ghost small" :disabled="busy" @click="loadNativeStrings(true)">
            Filter
          </button>
        </div>
        <p v-if="nativeStringsError" class="error">{{ nativeStringsError }}</p>
        <ul v-if="nativeStrings.length" class="native-strings-list">
          <li v-for="item in nativeStrings" :key="item.address">
            <span class="mono muted">{{ item.address }}</span>
            <span class="mono native-string-value">{{ item.value }}</span>
          </li>
        </ul>
        <p v-else-if="!nativeStringsBusy" class="muted empty">No strings matched.</p>
        <div v-if="nativeStrings.length < nativeStringTotal" class="actions">
          <button class="ghost" :disabled="busy" @click="loadNativeStrings(false)">
            Load more ({{ nativeStringTotal - nativeStrings.length }} left)
          </button>
        </div>
      </article>
    </div>

    <details v-if="nativeId || peId" class="advanced-native-panel">
      <summary>Advanced native tools: patch bytes, live debugger, C mod injection</summary>
      <p class="muted hint">
        Optional tools for experienced users — they need low-level knowledge
        (assembly, addresses, ptrace). Browsing functions, pseudo-C, strings and
        PE metadata above works without opening this section.
      </p>
      <div class="m6-panels">
      <article class="card m6-card">
        <div class="card-head">
          <div>
            <h3>Native patch &amp; journal</h3>
            <p class="muted m6-lede">
              Patch executable bytes with a small assembler or raw hex. Target a
              native ELF/PE file on disk (backup, journal, hash-guarded revert) or
              live process memory via ptrace. For single-player and offline use.
            </p>
          </div>
          <button class="ghost small" :disabled="busy" @click="loadNativePatches">
            Refresh journal
          </button>
        </div>
        <div class="m6-row">
          <div>
            <label class="field" for="patch-target">Patch target</label>
            <select id="patch-target" v-model="patchTarget" :disabled="busy">
              <option value="elf" :disabled="!nativeId">Open native ELF (disk)</option>
              <option value="pe" :disabled="!peId">Open PE file (disk)</option>
              <option value="process">Live process memory (ptrace)</option>
            </select>
          </div>
          <div class="grow">
            <label class="field" for="patch-address">Address (hex VA/RVA)</label>
            <input
              id="patch-address"
              v-model="patchAddress"
              type="text"
              placeholder="e.g. 0x401196 or 0x140001030"
              :disabled="busy"
              spellcheck="false"
            />
          </div>
          <div v-if="patchTarget === 'process'">
            <label class="field" for="patch-pid">Process id</label>
            <div class="m6-inline">
              <input id="patch-pid" v-model="patchPid" type="text" placeholder="pid" :disabled="busy" />
              <button class="ghost small" :disabled="busy" @click="useDiscoveredPid('patch')">Use game</button>
            </div>
          </div>
        </div>
        <label class="field" for="patch-source">Patch source</label>
        <textarea
          id="patch-source"
          v-model="patchSource"
          class="source-editor"
          rows="4"
          spellcheck="false"
          :disabled="busy"
        ></textarea>
        <div class="m6-row m6-row-end">
          <label class="toggle-row m6-toggle">
            <input v-model="patchAssembler" type="checkbox" />
            <span>Simple x86-64 assembler (unchecked = raw hex bytes)</span>
          </label>
          <div class="grow">
            <label class="field" for="patch-note">Note</label>
            <input id="patch-note" v-model="patchNote" type="text" placeholder="optional note" :disabled="busy" />
          </div>
          <button class="ghost" :disabled="busy" @click="assemblePatchPreview">Assemble preview</button>
          <button class="primary" :disabled="busy" @click="applyNativePatch">
            {{ patchBusy ? "Applying…" : "Apply patch" }}
          </button>
          <button
            v-if="nativeSelectedFunction"
            class="ghost small"
            :disabled="busy"
            @click="useSelectedNativeFunctionAddress"
          >
            Use selected function
          </button>
        </div>
        <p v-if="patchPreview" class="muted mono m6-preview">
          <template v-if="patchPreview.success">assembled {{ patchPreview.length }} bytes: {{ patchPreview.bytesHex }}</template>
          <template v-else>assembly error: {{ patchPreview.error }}</template>
        </p>
        <p v-if="nativePatchNotice" class="ok notice">{{ nativePatchNotice }}</p>
        <p v-if="nativePatchError" class="error">{{ nativePatchError }}</p>
        <ul v-if="nativePatches.length" class="patch-list native-patch-list">
          <li v-for="patch in nativePatches" :key="patch.id">
            <div class="patch-main">
              <div>
                <span class="chip" :class="patch.active ? 'chip-warn' : 'chip-ok'">
                  {{ patch.active ? "active" : "reverted" }}
                </span>
                <span class="mono patch-signature">{{ patch.target }} · {{ patch.address }}</span>
              </div>
              <div class="muted patch-meta">
                {{ patch.id }} · {{ patch.target === "process" ? `pid ${patch.pid}` : patch.filePath }} · {{ patch.appliedAtUtc }}
                <template v-if="patch.note"> · {{ patch.note }}</template>
              </div>
              <div class="muted mono patch-backup">
                orig {{ patch.originalBytesHex }} → patch {{ patch.patchedBytesHex }}
              </div>
            </div>
            <button
              v-if="patch.active"
              class="small ghost danger"
              :disabled="busy"
              @click="revertNativePatch(patch)"
            >
              {{ patchRevertBusy === patch.id ? "Reverting…" : "Revert" }}
            </button>
          </li>
        </ul>
        <p v-else class="muted hint">No native patches recorded in the journal yet.</p>
      </article>

      <article class="card m6-card">
        <div class="card-head">
          <div>
            <h3>Live ptrace debugger</h3>
            <p class="muted m6-lede">
              Software breakpoints (INT3), single-step, register view and a
              hardware write watchpoint (DR0/DR7). Best-effort single-thread
              focus; ptrace permissions follow Linux yama rules. Attach stops the
              selected thread; detach resumes it.
            </p>
          </div>
          <span v-if="debugSessionId" class="chip chip-ok mono">{{ debugSessionId }}</span>
        </div>
        <div class="m6-row m6-row-end">
          <div>
            <label class="field" for="debug-pid">Process id</label>
            <div class="m6-inline">
              <input id="debug-pid" v-model="debugPid" type="text" placeholder="pid" :disabled="busy" />
              <button class="ghost small" :disabled="busy" @click="useDiscoveredPid('debug')">Use game</button>
            </div>
          </div>
          <div class="small-input">
            <label class="field" for="debug-timeout">Timeout (ms)</label>
            <input id="debug-timeout" v-model.number="debugTimeoutMs" type="number" min="0" max="30000" :disabled="busy" />
          </div>
          <button class="primary" :disabled="busy || !!debugSessionId" @click="debugAttach">Attach</button>
          <button class="ghost danger" :disabled="busy || !debugSessionId" @click="debugDetach">Detach</button>
        </div>
        <template v-if="debugSessionId">
          <div class="m6-row m6-row-end">
            <div class="grow">
              <label class="field" for="debug-bp">Breakpoint address</label>
              <input id="debug-bp" v-model="debugBreakpointAddress" type="text" placeholder="e.g. 0x401196" :disabled="busy" />
            </div>
            <button class="ghost small" :disabled="busy || !nativeSelectedFunction" @click="useSelectedNativeBreakpoint">Use selected fn</button>
            <button class="ghost" :disabled="busy" @click="runDebugAction('setBreakpoint')">Set breakpoint</button>
            <button class="ghost" :disabled="busy" @click="runDebugAction('removeBreakpoint')">Remove</button>
          </div>
          <div class="m6-row m6-row-end">
            <div class="grow">
              <label class="field" for="debug-wp">Hardware watchpoint address (write)</label>
              <input id="debug-wp" v-model="debugWatchpointAddress" type="text" placeholder="e.g. 0x404048" :disabled="busy" />
            </div>
            <div class="small-input">
              <label class="field" for="debug-wp-len">Length</label>
              <select id="debug-wp-len" v-model.number="debugWatchLength" :disabled="busy">
                <option v-for="len in debugWatchOptions" :key="len" :value="len">{{ len }}</option>
              </select>
            </div>
            <button class="ghost" :disabled="busy" @click="runDebugAction('setWatchpoint')">Set watchpoint</button>
            <button class="ghost" :disabled="busy" @click="runDebugAction('removeWatchpoint')">Remove</button>
          </div>
          <div class="actions">
            <button class="primary" :disabled="busy" @click="runDebugAction('continue')">Continue</button>
            <button class="ghost" :disabled="busy" @click="runDebugAction('step')">Single step</button>
            <button class="ghost" :disabled="busy" @click="runDebugAction('wait')">Wait</button>
          </div>
        </template>
        <p v-if="debugNotice" class="ok notice">{{ debugNotice }}</p>
        <p v-if="debugError" class="error">{{ debugError }}</p>
        <p v-if="debugStop" class="muted mono m6-preview">
          running={{ debugStop.running }} · exited={{ debugStop.exited }} · reason={{ debugStop.reason }}
          · signal={{ debugStop.signal }}
          <template v-if="debugStop.breakpointAddress"> · bp={{ debugStop.breakpointAddress }}</template>
          <template v-if="debugStop.watchpointAddress"> · wp={{ debugStop.watchpointAddress }}</template>
        </p>
        <div v-if="debugRegisters" class="register-grid">
          <span v-for="(value, name) in debugRegisters" :key="name" class="mono field-chip register-chip">
            {{ name }}={{ value }}
          </span>
        </div>
      </article>

      <article class="card m6-card">
        <div class="card-head">
          <div>
            <h3>Native mod compile &amp; inject</h3>
            <p class="muted m6-lede">
              Compiles C source to a shared library with the system compiler
              (gcc/clang) in the local data directory, then injects it into a
              stopped target via ptrace remote <code>dlopen</code>. Constructors
              run in the target process. For single-player and offline use.
            </p>
          </div>
          <button class="ghost small" :disabled="busy" @click="useDiscoveredPid('mod')">Use game pid</button>
        </div>
        <div class="m6-row m6-row-end">
          <div>
            <label class="field" for="mod-name">Module name</label>
            <input id="mod-name" v-model="modName" type="text" :disabled="busy" />
          </div>
          <div class="grow">
            <label class="field" for="mod-flags">Extra compiler flags (optional, space-separated)</label>
            <input id="mod-flags" v-model="modExtraFlags" type="text" placeholder="-lm" :disabled="busy" />
          </div>
        </div>
        <label class="field" for="mod-source">Mod C source</label>
        <textarea
          id="mod-source"
          v-model="modSource"
          class="source-editor"
          rows="7"
          spellcheck="false"
          :disabled="busy"
          placeholder="#include &lt;stdio.h&gt;&#10;__attribute__((constructor)) static void on_load(void) { /* ... */ }"
        ></textarea>
        <div class="actions">
          <button class="primary" :disabled="busy || !modSource.trim()" @click="compileMod">
            {{ modBusy ? "Compiling…" : "Compile .so" }}
          </button>
        </div>
        <p v-if="modNotice" class="ok notice">{{ modNotice }}</p>
        <p v-if="modError" class="error">{{ modError }}</p>
        <pre v-if="modResult && modResult.diagnostics" class="code-block m6-diagnostics">{{ modResult.diagnostics }}</pre>
        <div class="m6-row m6-row-end">
          <div class="grow">
            <label class="field" for="mod-path">Compiled .so path</label>
            <input id="mod-path" v-model="modInjectPath" type="text" placeholder="/path/to/mod.so" :disabled="busy" />
          </div>
          <div>
            <label class="field" for="mod-pid">Target pid</label>
            <input id="mod-pid" v-model="modInjectPid" type="text" placeholder="pid" :disabled="busy" />
          </div>
          <button class="primary" :disabled="busy || !modInjectPath.trim()" @click="injectMod">
            {{ modBusy ? "Injecting…" : "Inject via dlopen" }}
          </button>
        </div>
      </article>
      </div>
    </details>

    <div v-if="assemblyId" class="workbench">
      <article class="card browser-card">
        <div class="card-head">
          <h3>{{ searchResult ? "Search results" : "Types" }}</h3>
          <button
            v-if="!searchResult"
            class="ghost"
            :disabled="busy"
            @click="loadTypes(true)"
          >
            Refresh
          </button>
        </div>

        <template v-if="searchResult">
          <div v-if="searchResult.types.length" class="result-section">
            <h4>Types</h4>
            <div class="item-list">
              <button
                v-for="type in searchResult.types"
                :key="type.token"
                class="list-item"
                :class="{ active: selectedType?.token === type.token }"
                :disabled="busy"
                @click="selectType(type.token)"
              >
                <span class="item-main">{{ type.fullName }}</span>
                <span class="item-meta">{{ type.kind }} · {{ type.methodCount }} methods</span>
              </button>
            </div>
          </div>
          <div v-if="searchResult.methods.length" class="result-section">
            <h4>Methods</h4>
            <div class="item-list">
              <button
                v-for="hit in searchResult.methods"
                :key="hit.methodToken"
                class="list-item"
                :disabled="busy"
                @click="selectSearchMethod(hit)"
              >
                <span class="item-main mono">{{ hit.signature }}</span>
                <span class="item-meta">{{ hit.typeFullName }} · {{ hit.methodToken }}</span>
              </button>
            </div>
          </div>
          <p
            v-if="!searchResult.types.length && !searchResult.methods.length"
            class="muted"
          >
            No matching types or methods.
          </p>
        </template>

        <template v-else>
          <div class="filter-row">
            <input
              v-model="typeFilter"
              type="text"
              placeholder="Filter types"
              :disabled="busy"
              spellcheck="false"
              @keyup.enter="loadTypes(true)"
            />
            <button class="ghost small" :disabled="busy" @click="loadTypes(true)">
              Filter
            </button>
          </div>
          <p v-if="typesError" class="error">{{ typesError }}</p>
          <div class="item-list types-list">
            <button
              v-for="type in types"
              :key="type.token"
              class="list-item"
              :class="{ active: selectedType?.token === type.token }"
              :disabled="busy"
              @click="selectType(type.token)"
            >
              <span class="item-main">{{ type.fullName }}</span>
              <span class="item-meta">
                {{ type.kind }}<template v-if="type.baseType"> : {{ type.baseType }}</template>
                · {{ type.methodCount }}m / {{ type.fieldCount }}f
              </span>
            </button>
          </div>
          <p v-if="!types.length && !typesBusy" class="muted">
            No types matched.
          </p>
          <div v-if="types.length < typeTotal" class="actions">
            <button class="ghost" :disabled="busy" @click="loadTypes(false)">
              Load more ({{ typeTotal - types.length }} left)
            </button>
          </div>
        </template>
      </article>

      <article class="card detail-card">
        <p v-if="typeError" class="error">{{ typeError }}</p>
        <template v-if="selectedType">
          <div class="type-head">
            <div>
              <h3>{{ selectedType.fullName }}</h3>
              <p class="muted type-meta">
                {{ selectedType.kind }}<template v-if="selectedType.baseType"> : {{ selectedType.baseType }}</template>
                · {{ selectedType.token }}
              </p>
            </div>
          </div>

          <div v-if="selectedType.fields.length" class="fields-box">
            <h4>Fields</h4>
            <div class="field-list">
              <span
                v-for="field in selectedType.fields"
                :key="field.token"
                class="mono field-chip"
              >
                {{ field.accessibility }} {{ field.isStatic ? "static " : "" }}{{ field.typeName }} {{ field.name }}
              </span>
            </div>
          </div>

          <h4>Methods ({{ selectedType.methods.length }})</h4>
          <div class="item-list method-list">
            <button
              v-for="method in selectedType.methods"
              :key="method.token"
              class="list-item"
              :class="{ active: decompiled?.methodToken === method.token }"
              :disabled="busy"
              @click="decompileMethod(method.token, method.name)"
            >
              <span class="item-main mono">{{ formatMethodLabel(method) }}</span>
              <span class="item-meta">
                {{ method.ilSize }} IL bytes<template v-if="method.isAbstract"> · abstract</template>
              </span>
            </button>
          </div>
        </template>
        <p v-else class="muted empty">
          Pick a type to see its fields and methods, or search for a method.
        </p>
      </article>

      <article class="card output-card">
        <p v-if="methodError" class="error">{{ methodError }}</p>
        <p v-else-if="methodBusy" class="muted">Decompiling…</p>
        <template v-else-if="decompiled">
          <div class="output-head">
            <div>
              <h3>{{ selectedMethodName || decompiled.signature }}</h3>
              <p class="muted mono">{{ decompiled.signature }} · {{ decompiled.methodToken }}</p>
            </div>
            <div class="output-actions">
              <span
                class="chip"
                :class="decompiled.fullySupported ? 'chip-ok' : 'chip-warn'"
              >
                {{ decompiled.fullySupported ? "supported subset" : `${decompiled.unsupportedCount} approximated` }}
              </span>
              <button
                class="ghost small"
                :disabled="busy"
                @click="toggleEditor"
              >
                {{ editOpen ? "Hide editor" : "Edit & compile" }}
              </button>
              <button
                class="ghost small"
                :disabled="busy"
                @click="toggleLinkPanel"
              >
                {{ linkPanelOpen ? "Hide watch links" : "Link to watch…" }}
              </button>
              <button
                class="ghost small"
                :disabled="busy"
                @click="loadXrefs"
              >
                {{ xrefsBusy ? "Finding callers…" : "Find callers" }}
              </button>
            </div>
          </div>

          <div class="pane simple-mod-pane">
            <h4>Make a simple mod (no code needed)</h4>
            <p class="muted hint">
              Pick what this method should do. GameBench writes the C# for you,
              compiles it, saves a backup, and patches only this method in the
              DLL. Restart the game to see the change. Works for Unity C# (Mono)
              games; for value mods in IL2CPP games such as Megabonk, use the
              Memory scanner's <strong>Lock value</strong> instead.
            </p>
            <p v-if="!simpleModEditable" class="muted">
              One-click recipes are not available for constructors, generic or
              abstract methods. You can still use Edit &amp; compile below.
            </p>
            <template v-else>
              <div class="simple-mod-buttons">
                <template v-if="simpleIsBool">
                  <button
                    class="small primary"
                    :disabled="busy"
                    @click="applySimpleMod('true')"
                  >
                    {{ simpleModBusy === "true" ? "Applying…" : "Always return true" }}
                  </button>
                  <button
                    class="small ghost"
                    :disabled="busy"
                    @click="applySimpleMod('false')"
                  >
                    {{ simpleModBusy === "false" ? "Applying…" : "Always return false" }}
                  </button>
                </template>
                <template v-if="simpleIsVoid">
                  <button
                    class="small primary"
                    :disabled="busy"
                    @click="applySimpleMod('empty')"
                  >
                    {{ simpleModBusy === "empty" ? "Applying…" : "Do nothing (empty method)" }}
                  </button>
                </template>
                <template v-if="simpleIsNumeric">
                  <button
                    class="small primary"
                    :disabled="busy"
                    @click="applySimpleMod('zero')"
                  >
                    {{ simpleModBusy === "zero" ? "Applying…" : "Return 0" }}
                  </button>
                  <button
                    class="small ghost"
                    :disabled="busy"
                    @click="applySimpleMod('one')"
                  >
                    {{ simpleModBusy === "one" ? "Applying…" : "Return 1" }}
                  </button>
                </template>
                <template v-if="simpleIsString">
                  <button
                    class="small primary"
                    :disabled="busy"
                    @click="applySimpleMod('empty_text')"
                  >
                    {{ simpleModBusy === "empty_text" ? "Applying…" : "Return empty text" }}
                  </button>
                </template>
                <button
                  v-if="!simpleIsVoid && !simpleIsBool && !simpleIsNumeric && !simpleIsString"
                  class="small primary"
                  :disabled="busy"
                  @click="applySimpleMod('default')"
                >
                  {{ simpleModBusy === "default" ? "Applying…" : "Return default / empty value" }}
                </button>
              </div>
              <div v-if="simpleIsNumeric" class="simple-mod-custom">
                <input
                  v-model="simpleModValue"
                  type="text"
                  :placeholder="simpleIsFloating ? 'Return a decimal number, e.g. 1.5' : 'Return a whole number, e.g. 99'"
                  :disabled="busy"
                  spellcheck="false"
                  @keyup.enter="applySimpleMod('custom')"
                />
                <button
                  class="small ghost"
                  :disabled="busy || simpleModCustomInvalid"
                  @click="applySimpleMod('custom')"
                >
                  {{ simpleModBusy === "custom" ? "Applying…" : "Return this value" }}
                </button>
              </div>
            </template>
            <p v-if="simpleModNotice" class="ok notice">{{ simpleModNotice }}</p>
            <p v-if="simpleModError" class="error">{{ simpleModError }}</p>
          </div>

          <div class="pane">
            <h4>C-like pseudocode</h4>
            <pre class="code-block">{{ decompiled.source }}</pre>
            <p v-if="!decompiled.fullySupported" class="muted hint">
              Unsupported IL opcodes are annotated in the output. Branching/loops
              use labels + goto rather than fully structured C#.
            </p>
          </div>

          <div v-if="editOpen" class="pane editor-pane">
            <h4>Edit &amp; compile C# method</h4>
            <p class="muted hint">
              Edit the full method declaration and body. Only this method is
              compiled against a generated stub of
              <code>{{ decompiled.declaringType }}</code>, then written into the
              DLL on disk. The original DLL is backed up in the local data
              directory first.
            </p>
            <textarea
              v-model="editSource"
              class="source-editor"
              rows="14"
              spellcheck="false"
              :disabled="compileBusy || applyBusy"
            ></textarea>
            <div class="editor-row">
              <input
                v-model="editNote"
                class="edit-note"
                type="text"
                placeholder="Optional patch note (saved in journal)"
                spellcheck="false"
                :disabled="compileBusy || applyBusy"
              />
              <button
                class="ghost"
                :disabled="busy || !editSource.trim()"
                @click="runPreview"
              >
                {{ compileBusy ? "Compiling…" : "Preview compile" }}
              </button>
              <button
                class="primary"
                :disabled="busy || !editSource.trim()"
                @click="applyPatch"
              >
                {{ applyBusy ? "Applying…" : "Apply patch to DLL" }}
              </button>
            </div>
            <p v-if="patchNotice" class="ok notice">{{ patchNotice }}</p>
            <p v-if="patchError" class="error">{{ patchError }}</p>
            <div v-if="preview" class="compile-result">
              <p :class="preview.success ? 'ok' : 'error'">
                {{ preview.success ? "Compile succeeded — ready to apply" : "Compile failed" }}
              </p>
              <ul v-if="preview.diagnostics.length" class="diagnostic-list">
                <li v-for="(diagnostic, index) in preview.diagnostics" :key="index">
                  <span class="mono">{{ diagnostic.severity }} {{ diagnostic.id }}</span>
                  <template v-if="diagnostic.line">
                    ({{ diagnostic.line }}:{{ diagnostic.column }})
                  </template>
                  {{ diagnostic.message }}
                </li>
              </ul>
            </div>
          </div>

          <div v-if="linkPanelOpen" class="pane link-pane">
            <div class="pane-head">
              <h4>Link this method to a watched address</h4>
              <button class="ghost small" :disabled="watchesBusy" @click="loadWatches">
                {{ watchesBusy ? "Loading…" : "Refresh watchlist" }}
              </button>
            </div>
            <p class="muted hint">
              Linking stores the assembly path and metadata token on the watch
              entry and in saved tables, so the Watchlist tab can jump back to
              this method.
            </p>
            <p v-if="linkNotice" class="ok notice">{{ linkNotice }}</p>
            <p v-if="linkError" class="error">{{ linkError }}</p>
            <div v-if="watches.length" class="watch-link-list">
              <div v-for="watch in watches" :key="watch.id" class="watch-link-row">
                <div>
                  <span class="mono">{{ watch.address }}</span>
                  <span class="muted"> · {{ watch.valueType }} · {{ watch.value }}</span>
                  <span v-if="watch.notes" class="muted"> · {{ watch.notes }}</span>
                  <div v-if="watch.linkedMethod" class="muted linked-current">
                    linked: {{ watch.linkedMethod.signature }}
                  </div>
                </div>
                <button
                  class="small primary"
                  :disabled="busy || linkBusyId === watch.id || isLinkedToCurrent(watch)"
                  @click="linkWatch(watch)"
                >
                  {{ isLinkedToCurrent(watch) ? "Linked" : linkBusyId === watch.id ? "Linking…" : "Link" }}
                </button>
              </div>
            </div>
            <p v-else class="muted">
              No watched addresses yet. Add one from a Memory scanner result row,
              then refresh this list.
            </p>
          </div>

          <p v-if="xrefsError" class="error">{{ xrefsError }}</p>
          <div v-if="xrefs" class="pane">
            <h4>Callers in this assembly ({{ xrefs.count }})</h4>
            <ul v-if="xrefs.xrefs.length" class="xref-list">
              <li v-for="(xref, index) in xrefs.xrefs" :key="index">
                <button
                  class="link-button mono"
                  :disabled="busy"
                  @click="decompileFromXref(xref)"
                >
                  {{ xref.callerType }} · {{ xref.signature }}
                </button>
                <span class="muted">
                  at {{ xref.offset }} ({{ xref.opCode }})
                </span>
              </li>
            </ul>
            <p v-else class="muted">No callers found inside this assembly.</p>
          </div>

          <div class="pane patch-history-pane">
            <div class="pane-head">
              <h4>Patch history ({{ patches.length }})</h4>
              <button class="ghost small" :disabled="busy" @click="loadPatches">
                {{ patchesBusy ? "Loading…" : "Refresh" }}
              </button>
            </div>
            <p class="muted hint">
              Append-only local journal under <code>patches/journal.jsonl</code>.
              Reverts restore the saved backup after checking the current file
              hash; revert newer patches first.
            </p>
            <p v-if="patchesError" class="error">{{ patchesError }}</p>
            <ul v-if="patches.length" class="patch-list">
              <li v-for="patch in patches" :key="patch.id">
                <div class="patch-main">
                  <div>
                    <span
                      class="chip"
                      :class="patch.active ? 'chip-warn' : 'chip-ok'"
                    >
                      {{ patch.active ? "active" : "reverted" }}
                    </span>
                    <span class="mono patch-signature">{{ patch.methodSignature }}</span>
                  </div>
                  <div class="muted patch-meta">
                    {{ patch.id }} · {{ patch.appliedAtUtc }}
                    <template v-if="patch.note"> · {{ patch.note }}</template>
                  </div>
                  <div class="muted mono patch-backup">{{ patch.backupPath }}</div>
                </div>
                <button
                  v-if="patch.active"
                  class="small ghost danger"
                  :disabled="busy"
                  @click="revertPatch(patch)"
                >
                  {{ revertBusy === patch.id ? "Reverting…" : "Revert" }}
                </button>
              </li>
            </ul>
            <p v-else class="muted empty">No patches recorded for this assembly.</p>
          </div>

          <div class="pane">
            <h4>IL ({{ decompiled.instructions.length }} instructions)</h4>
            <div class="il-wrap">
              <table class="il-table">
                <thead>
                  <tr><th>Offset</th><th>OpCode</th><th>Operand</th></tr>
                </thead>
                <tbody>
                  <tr
                    v-for="instruction in decompiled.instructions"
                    :key="instruction.offset"
                  >
                    <td class="mono">{{ instruction.offsetHex }}</td>
                    <td class="mono">{{ instruction.opCode }}</td>
                    <td class="mono">{{ instruction.operand }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </div>
        </template>
        <p v-else class="muted empty">
          Select a method to see its decompiled C-like source and IL disassembly.
        </p>
      </article>
    </div>
  </section>
</template>

<style scoped>
.decompiler {
  display: block;
}

.view-intro {
  margin: 0 0 24px;
}

.view-intro h2 {
  margin: 0 0 8px;
  font-size: 28px;
  line-height: 1.2;
  font-weight: 500;
  letter-spacing: -0.01em;
}

.lede {
  max-width: 760px;
  margin: 0;
  color: var(--text-2);
  font-size: 14px;
}

.card {
  padding: 20px;
  border: 1px solid var(--border);
  border-radius: var(--radius-card);
  background: var(--surface);
}

.assembly-card {
  margin-bottom: 20px;
}

.game-source {
  padding-bottom: 16px;
  margin-bottom: 4px;
  border-bottom: 1px solid var(--border);
}

.game-source-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
}

.game-source-head h3 {
  margin: 0 0 4px;
}

.game-source-lede {
  margin: 0;
  max-width: 700px;
  font-size: 13px;
}

.game-process-row {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px;
  margin-top: 16px;
}

.game-process-select {
  flex: 1 1 260px;
  min-width: 0;
}

.game-process-select select {
  min-height: 0;
}

.toggle-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  margin-top: 12px;
  font-size: 13px;
  color: var(--text-2);
  cursor: pointer;
}

.toggle-row input[type="checkbox"] {
  width: auto;
  margin: 2px 0 0;
  padding: 0;
  flex: 0 0 auto;
  accent-color: var(--accent);
}

.discovery-box {
  margin-top: 16px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.discovery-summary {
  font-size: 13px;
  display: grid;
  gap: 4px;
}

.discovery-path,
.candidate-path {
  font-size: 12px;
  overflow-wrap: anywhere;
}

.candidate-list {
  display: grid;
  gap: 8px;
  margin-top: 12px;
}

.candidate-row {
  display: flex;
  align-items: flex-start;
  gap: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface);
}

.candidate-row.recommended {
  border-color: var(--accent-border);
  box-shadow: inset 3px 0 0 var(--accent);
}

.recommended-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-top: 12px;
  padding: 12px;
  border: 1px solid var(--accent-border);
  border-radius: var(--radius-control);
  background: var(--accent-soft);
}

.advanced-native-panel {
  margin-bottom: 20px;
  padding: 14px 20px;
  border: 1px solid var(--border);
  border-radius: var(--radius-card);
  background: var(--surface);
}

.advanced-native-panel > summary {
  cursor: pointer;
  color: var(--text);
  font-size: 14px;
  font-weight: 500;
}

.advanced-native-panel > summary:hover {
  color: var(--accent-ink);
}

.advanced-native-panel[open] > summary {
  margin-bottom: 12px;
}

.advanced-native-panel .m6-panels {
  margin-top: 16px;
  margin-bottom: 0;
}

.candidate-main {
  flex: 1 1 auto;
  min-width: 0;
}

.candidate-name {
  font-size: 13px;
  overflow-wrap: anywhere;
}

.candidate-meta {
  margin-top: 4px;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.warn-banner {
  margin: 12px 0 0;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-left: 2px solid var(--accent);
  border-radius: var(--radius-control);
  background: var(--warn-soft);
  color: var(--warn);
  font-size: 13px;
  line-height: 1.5;
}

.manual-hint {
  margin: 12px 0 0;
}

.native-loader-card,
.pe-card {
  margin-bottom: 20px;
}

.native-lede {
  margin: 0;
  max-width: 760px;
  font-size: 13px;
}

.native-info {
  margin-top: 16px;
}

.import-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.native-workbench {
  margin-bottom: 20px;
}

.native-function-list {
  max-height: 420px;
  overflow: auto;
}

.native-meta-line {
  font-size: 13px;
  line-height: 1.6;
}

.native-ref-chip {
  display: inline-block;
  margin: 2px 4px 2px 0;
  padding: 2px 8px;
  border-radius: 4px;
  background: var(--surface-2);
  font-size: 12px;
  overflow-wrap: anywhere;
}

.native-block-list {
  max-height: 220px;
  overflow: auto;
}

.native-unsupported-row td {
  background: var(--warn-soft);
}

.native-strings-list {
  margin: 8px 0 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 4px;
  max-height: 280px;
  overflow: auto;
  font-size: 12px;
}

.native-strings-list li {
  display: flex;
  gap: 12px;
  padding: 4px 8px;
  border-radius: 4px;
  background: var(--surface-2);
}

.native-string-value {
  overflow-wrap: anywhere;
}

.m6-panels {
  display: grid;
  gap: 20px;
  margin-bottom: 20px;
}

.m6-card {
  margin-bottom: 0;
}

.m6-lede {
  margin: 0;
  max-width: 800px;
  font-size: 13px;
}

.m6-row {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px;
  margin-top: 12px;
}

.m6-row-end {
  align-items: flex-end;
}

.m6-inline {
  display: flex;
  align-items: center;
  gap: 8px;
}

.m6-inline input {
  width: 112px;
}

.m6-toggle {
  margin-top: 0;
  align-items: center;
}

.m6-preview {
  margin: 12px 0 0;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.m6-diagnostics {
  margin-top: 12px;
  max-height: 220px;
}

.native-patch-list {
  margin-top: 12px;
}

.register-grid {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  margin-top: 12px;
}

.register-chip {
  font-size: 12px;
}

.open-row,
.search-row,
.filter-row,
.output-head {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px;
}

.search-row {
  margin-top: 16px;
}

.grow {
  flex: 1 1 280px;
}

.field {
  display: block;
  margin: 0 0 4px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-2);
}

input:not([type="checkbox"]),
select {
  width: 100%;
  padding: 8px 12px;
  border: 1px solid var(--border-strong);
  border-radius: var(--radius-control);
  background: var(--surface-2);
  color: var(--text);
  font-size: 13px;
  outline: none;
  transition: border-color 140ms var(--ease);
}

input[type="number"] {
  font-variant-numeric: tabular-nums;
}

input:not([type="checkbox"]):focus,
select:focus {
  border-color: var(--accent);
}

.filter-row input {
  flex: 1 1 auto;
}

.filter-row {
  margin-bottom: 12px;
  flex-wrap: nowrap;
}

button {
  cursor: pointer;
  border: 1px solid transparent;
  border-radius: var(--radius-control);
  padding: 8px 12px;
  background: var(--surface-2);
  color: var(--text);
  font-size: 13px;
  font-weight: 500;
  transition:
    background-color 140ms var(--ease),
    border-color 140ms var(--ease),
    color 140ms var(--ease);
}

button:disabled {
  cursor: not-allowed;
  opacity: 0.45;
}

button.small {
  padding: 4px 10px;
  font-size: 12px;
  border-radius: var(--radius-control);
}

.primary {
  background: var(--primary-bg);
  color: var(--primary-fg);
  border-color: var(--primary-bg);
}

.primary:hover:not(:disabled) {
  background: var(--primary-bg-hover);
  border-color: var(--primary-bg-hover);
}

.ghost {
  background: transparent;
  color: var(--text-2);
  border-color: var(--border-strong);
}

.ghost:hover:not(:disabled) {
  background: var(--surface-2);
  color: var(--text);
}

.ghost.danger {
  color: var(--danger);
  border-color: var(--border);
}

.ghost.danger:hover:not(:disabled) {
  background: var(--danger-soft);
  border-color: var(--danger);
}

.muted {
  color: var(--text-2);
  font-size: 13px;
}

.mono {
  font-family: var(--font-mono);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}

.error {
  margin: 12px 0 0;
  color: var(--danger);
  font-size: 13px;
  overflow-wrap: anywhere;
}

.ok {
  color: var(--ok);
}

.assembly-info {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 12px 16px;
  margin-top: 16px;
  font-size: 13px;
}

.assembly-info div {
  min-width: 0;
}

.label {
  display: block;
  margin-bottom: 2px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-3);
}

.path-text {
  overflow-wrap: anywhere;
  font-size: 12px;
}

.search-summary {
  margin: 12px 0 0;
}

.quick-search-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-top: 12px;
  font-size: 13px;
}

.workbench {
  display: grid;
  grid-template-columns: minmax(0, 1.1fr) minmax(0, 1fr);
  gap: 20px;
}

.applied-mods-card {
  grid-column: 1 / -1;
}

.applied-mod-list {
  margin-top: 12px;
}

.simple-mod-pane {
  padding: 12px;
  border: 1px solid var(--accent-border);
  border-radius: var(--radius-control);
  background: var(--accent-soft);
}

.simple-mod-buttons {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 12px;
}

.simple-mod-custom {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-top: 12px;
}

.simple-mod-custom input {
  flex: 1 1 220px;
  max-width: 360px;
}

.browser-card,
.detail-card {
  min-height: 260px;
}

.output-card {
  grid-column: 1 / -1;
}

.card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 12px;
}

h3 {
  margin: 0;
  font-size: 16px;
  font-weight: 500;
}

h4 {
  margin: 16px 0 8px;
  font-size: 14px;
  font-weight: 500;
  color: var(--text);
}

.result-section {
  margin-bottom: 12px;
}

.item-list {
  display: grid;
  gap: 4px;
  max-height: 340px;
  overflow: auto;
}

.types-list {
  max-height: 460px;
}

.method-list {
  max-height: 340px;
}

.list-item {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;
  width: 100%;
  padding: 8px 12px;
  text-align: left;
  border: 1px solid transparent;
  border-radius: var(--radius-control);
  background: transparent;
  color: var(--text);
  font-weight: 400;
  transition:
    background-color 140ms var(--ease),
    border-color 140ms var(--ease);
}

.list-item:hover:not(:disabled) {
  background: var(--surface-2);
}

.list-item.active {
  border-color: var(--accent-border);
  background: var(--accent-soft);
}

.item-main {
  font-size: 13px;
  overflow-wrap: anywhere;
}

.item-main.mono {
  font-size: 12px;
}

.item-meta {
  font-size: 12px;
  color: var(--text-3);
  overflow-wrap: anywhere;
}

.type-head {
  display: flex;
  justify-content: space-between;
  gap: 12px;
}

.type-meta {
  margin: 4px 0 0;
}

.fields-box {
  margin-top: 8px;
}

.field-list {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.field-chip {
  padding: 2px 8px;
  border: 1px solid var(--border);
  border-radius: 4px;
  background: var(--surface-2);
  font-size: 12px;
  line-height: 1.5;
}

.output-head {
  align-items: flex-start;
  justify-content: space-between;
}

.output-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.chip {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 4px;
  font-size: 12px;
  font-weight: 500;
  white-space: nowrap;
}

.chip-ok {
  background: var(--ok-soft);
  color: var(--ok);
}

.chip-warn {
  background: var(--warn-soft);
  color: var(--warn);
}

.pane {
  margin-top: 16px;
}

.pane > h4:first-child {
  margin-top: 0;
}

.code-block {
  margin: 8px 0 0;
  padding: 12px 16px;
  max-height: 380px;
  overflow: auto;
  border: 1px solid var(--code-border);
  border-radius: var(--radius-control);
  background: var(--code-bg);
  color: var(--code-fg);
  font-family: var(--font-mono);
  font-size: 12px;
  line-height: 1.55;
  white-space: pre;
}

.hint {
  margin: 8px 0 0;
  font-size: 12px;
  line-height: 1.55;
}

.hint code {
  font-family: var(--font-mono);
  font-size: 0.92em;
  padding: 1px 4px;
  border-radius: 4px;
  background: var(--surface-3);
  color: var(--text);
}

.il-wrap {
  margin-top: 8px;
  max-height: 320px;
  overflow: auto;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface);
}

.il-table {
  width: 100%;
  border-collapse: collapse;
  font-size: 12px;
}

.il-table th,
.il-table td {
  padding: 8px 12px;
  text-align: left;
  border-bottom: 1px solid var(--border);
}

.il-table th {
  position: sticky;
  top: 0;
  background: var(--surface-2);
  font-size: 12px;
  font-weight: 500;
  color: var(--text-3);
}

.il-table tbody tr:hover td {
  background: var(--surface-2);
}

.il-table tbody tr:last-child td {
  border-bottom: none;
}

.xref-list {
  margin: 8px 0 0;
  padding-left: 20px;
  display: grid;
  gap: 8px;
  font-size: 13px;
}

.link-button {
  border: none;
  padding: 0;
  border-radius: 0;
  background: transparent;
  color: var(--accent-ink);
  text-align: left;
  text-decoration: none;
  font-weight: 500;
}

.link-button:hover:not(:disabled) {
  background: transparent;
  text-decoration: underline;
}

.editor-pane,
.link-pane {
  padding: 16px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.source-editor {
  width: 100%;
  margin-top: 8px;
  padding: 12px;
  border: 1px solid var(--code-border);
  border-radius: var(--radius-control);
  background: var(--code-bg);
  color: var(--code-fg);
  font-family: var(--font-mono);
  font-size: 12px;
  line-height: 1.55;
  resize: vertical;
  outline: none;
  transition: border-color 140ms var(--ease);
}

.source-editor:focus {
  border-color: var(--accent);
}

.editor-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-top: 12px;
}

.edit-note {
  flex: 1 1 200px;
}

.compile-result {
  margin-top: 12px;
  font-size: 13px;
}

.compile-result p {
  margin: 0;
}

.diagnostic-list {
  margin: 8px 0 0;
  padding-left: 20px;
  display: grid;
  gap: 4px;
  font-size: 12px;
}

.pane-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.pane-head h4 {
  margin: 0;
}

.watch-link-list {
  display: grid;
  gap: 8px;
  margin-top: 8px;
}

.watch-link-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface);
  font-size: 13px;
}

.linked-current {
  margin-top: 4px;
  font-size: 12px;
}

.patch-list {
  margin: 8px 0 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 8px;
}

.patch-list li {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.patch-main {
  min-width: 0;
}

.patch-signature {
  margin-left: 8px;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.patch-meta,
.patch-backup {
  margin-top: 4px;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.notice {
  margin: 12px 0 0;
  font-size: 13px;
}

.empty {
  margin: 12px 0 0;
}

@media (max-width: 860px) {
  .workbench {
    grid-template-columns: 1fr;
  }
}
</style>
