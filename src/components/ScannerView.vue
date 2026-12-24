<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from "vue";
import {
  call,
  onEvent,
  type PointerScanResponse,
  type ScannerCompare,
  type ScannerHit,
  type ScannerMultiScanCandidate,
  type ScannerMultiScanResponse,
  type ScannerPageResponse,
  type ScannerProcess,
  type ScannerProcessSummary,
  type ScannerProgressEvent,
  type ScannerScanGroup,
  type ScannerScanResponse,
  type ScannerScanScope,
  type ScannerValueType,
  type SnapshotDiffResponse,
  type SnapshotInfo,
  type SnapshotListResponse,
  type SnapshotSaveResponse,
} from "../lib/bridge";
import { nav } from "../lib/navigation";

const VALUE_TYPES: ScannerValueType[] = [
  "U8",
  "I8",
  "U16",
  "I16",
  "U32",
  "I32",
  "U64",
  "I64",
  "F32",
  "F64",
  "Utf8String",
  "Utf16String",
  "BytePattern",
];

const COMPARE_MODES: ScannerCompare[] = [
  "Exact",
  "Changed",
  "Unchanged",
  "Increased",
  "Decreased",
];

const processes = ref<ScannerProcess[]>([]);
const processFilter = ref("");
const showLaunchers = ref(false);
const selectedPid = ref<number | null>(null);
const attachBusy = ref(false);
const attachError = ref("");
const attached = ref<ScannerProcessSummary | null>(null);

const valueType = ref<ScannerValueType>("U32");
const valueText = ref("");
const maxResults = ref(50000);
const scanScope = ref<ScannerScanScope>("WritableOnly");
const scanBusy = ref(false);
const smartScanBusy = ref(false);
const refineBusy = ref(false);
const refreshBusy = ref(false);
const undoBusy = ref(false);
const scanError = ref("");
const refreshNotice = ref("");
const refreshError = ref("");
const operationId = ref<string | null>(null);
const progress = ref<ScannerProgressEvent | null>(null);

const sessionId = ref<string | null>(null);
const hits = ref<ScannerHit[]>([]);
const hitCount = ref(0);
const truncated = ref(false);
const initialTruncated = ref(false);
const historyDepth = ref(0);
const elapsedMs = ref<number | null>(null);
const scanMaxResults = ref(50000);
const pageBusy = ref(false);
const compare = ref<ScannerCompare>("Changed");
const exactValue = ref("");
const changedAddresses = ref<Record<string, boolean>>({});
interface SmartGroup extends ScannerScanGroup {
  changedAddresses?: Record<string, boolean>;
}
const smartGroups = ref<SmartGroup[]>([]);
const activeSmartIndex = ref(-1);
const scanPid = ref<number | null>(null);
const scanValueType = ref<ScannerValueType>("U32");
const watchNotice = ref("");
const watchError = ref("");

const pointerTarget = ref("");
const pointerDepth = ref(2);
const pointerMaxResults = ref(50);
const pointerBusy = ref(false);
const pointerError = ref("");
const pointerResult = ref<PointerScanResponse | null>(null);

const snapshots = ref<SnapshotInfo[]>([]);
const snapshotLabel = ref("");
const snapshotBusy = ref(false);
const snapshotError = ref("");
const snapshotNotice = ref("");
const snapshotA = ref("");
const snapshotB = ref("");
const diffResult = ref<SnapshotDiffResponse | null>(null);
const diffBusy = ref(false);
const diffError = ref("");

let unlistenProgress: (() => void) | null = null;
let refreshTimer: number | null = null;
let opCounter = 0;

function shorten(text: string, max: number): string {
  return text.length <= max ? text : `${text.slice(0, max - 1)}…`;
}

const matchingProcesses = computed(() => {
  const query = processFilter.value.trim().toLowerCase();
  if (!query) return processes.value;
  return processes.value.filter(
    (p) =>
      p.name.toLowerCase().includes(query) ||
      (p.displayName ?? "").toLowerCase().includes(query) ||
      (p.executable ?? "").toLowerCase().includes(query) ||
      String(p.pid).includes(query) ||
      p.cmdline.toLowerCase().includes(query),
  );
});

const hiddenLauncherCount = computed(() =>
  showLaunchers.value
    ? 0
    : matchingProcesses.value.filter((p) => p.kind === "launcher").length,
);

const filteredProcesses = computed(() => {
  const visible = showLaunchers.value
    ? matchingProcesses.value
    : matchingProcesses.value.filter((p) => p.kind !== "launcher");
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

watch(filteredProcesses, (visible) => {
  if (!visible.length) return;
  if (
    selectedPid.value === null ||
    !visible.some((p) => p.pid === selectedPid.value)
  ) {
    selectedPid.value = visible[0]?.pid ?? null;
  }
});

const selectedProcess = computed(
  () => filteredProcesses.value.find((p) => p.pid === selectedPid.value) ?? null,
);

const attachedProcess = computed(
  () =>
    processes.value.find((p) => p.pid === attached.value?.pid) ?? null,
);

const scannedProcess = computed(
  () => processes.value.find((p) => p.pid === scanPid.value) ?? null,
);

const busy = computed(
  () =>
    scanBusy.value ||
    smartScanBusy.value ||
    refineBusy.value ||
    refreshBusy.value ||
    undoBusy.value ||
    attachBusy.value ||
    pageBusy.value ||
    pointerBusy.value ||
    snapshotBusy.value ||
    diffBusy.value,
);

const NUMERIC_TYPES: ScannerValueType[] = [
  "U8",
  "I8",
  "U16",
  "I16",
  "U32",
  "I32",
  "U64",
  "I64",
  "F32",
  "F64",
];

const isNumericSession = computed(() =>
  NUMERIC_TYPES.includes(scanValueType.value),
);

const isNumericInputType = computed(() =>
  NUMERIC_TYPES.includes(valueType.value),
);

const activeSmartGroup = computed(
  () => smartGroups.value[activeSmartIndex.value] ?? null,
);

const smartAllEmpty = computed(
  () =>
    smartGroups.value.length > 0 &&
    smartGroups.value.every(
      (group) => group.hitCount === 0 && (group.historyDepth ?? 0) === 0,
    ),
);

const canRefresh = computed(() => {
  if (busy.value) return false;
  if (smartGroups.value.length > 0) {
    return smartGroups.value.some(
      (group) =>
        group.hitCount > 0 && NUMERIC_TYPES.includes(group.valueType as ScannerValueType),
    );
  }
  return (
    sessionId.value !== null &&
    hitCount.value > 0 &&
    isNumericSession.value
  );
});

const canUndoRefine = computed(() => {
  if (busy.value) return false;
  if (smartGroups.value.length > 0) {
    return smartGroups.value.some((group) => (group.historyDepth ?? 0) > 0);
  }
  return sessionId.value !== null && historyDepth.value > 0;
});

const canQuickRefine = computed(() => {
  if (busy.value) return false;
  if (smartGroups.value.length > 0) {
    return smartGroups.value.some(
      (group) =>
        group.hitCount > 0 && NUMERIC_TYPES.includes(group.valueType as ScannerValueType),
    );
  }
  return (
    sessionId.value !== null &&
    hitCount.value > 0 &&
    isNumericSession.value
  );
});

const canSaveSnapshot = computed(
  () =>
    sessionId.value !== null &&
    !busy.value &&
    isNumericSession.value,
);

const progressPercent = computed(() => {
  const p = progress.value;
  if (!p || p.workTotal <= 0) return 0;
  return Math.max(0, Math.min(100, Math.round((p.workDone / p.workTotal) * 100)));
});

const valuePlaceholder = computed(() => {
  switch (valueType.value) {
    case "F32":
    case "F64":
      return "e.g. 123.5, 37%, or range 0.365..0.375";
    case "Utf8String":
      return "e.g. PlayerName";
    case "Utf16String":
      return "e.g. PlayerName";
    case "BytePattern":
      return "hex bytes with wildcards, e.g. DE AD ?? EF";
    default:
      return "e.g. 100, 37%, or range 36..38";
  }
});

interface PercentSuggestion {
  label: string;
  type: ScannerValueType;
  value: string;
  title: string;
}

function formatScanNumber(value: number): string {
  return Number.parseFloat(value.toFixed(6)).toString();
}

function normalizeScanValue(text: string, type: ScannerValueType): string {
  const trimmed = text.trim();
  if (!trimmed.endsWith("%") || !NUMERIC_TYPES.includes(type)) return trimmed;
  const numberText = trimmed.slice(0, -1).trim();
  const parsed = Number(numberText);
  if (!Number.isFinite(parsed)) return trimmed;
  if (type === "F32" || type === "F64") return formatScanNumber(parsed / 100);
  return String(Math.round(parsed));
}

const percentSuggestions = computed<PercentSuggestion[]>(() => {
  if (!NUMERIC_TYPES.includes(valueType.value)) return [];
  const raw = valueText.value.trim();
  if (!raw || raw.includes("..")) return [];
  const hasPercent = raw.endsWith("%");
  const numberText = hasPercent ? raw.slice(0, -1).trim() : raw;
  if (!/^(?:\d+\.?\d*|\.\d+)$/.test(numberText)) return [];

  const parsed = Number(numberText);
  if (!Number.isFinite(parsed)) return [];

  // Interpret 37 / 37% as 37 percent, and 0.37 typed with F32/F64 as 37 percent.
  const pct =
    hasPercent || !(valueType.value === "F32" || valueType.value === "F64")
      ? parsed
      : parsed <= 1
        ? parsed * 100
        : parsed;
  if (pct < 0.5 || pct > 1000) return [];

  const isWhole = Math.abs(pct - Math.round(pct)) < 1e-9;
  const tolerancePct = isWhole ? 0.5 : 0.05;
  const minFraction = (pct - tolerancePct) / 100;
  const maxFraction = (pct + tolerancePct) / 100;
  const fractionRange = `${formatScanNumber(minFraction)}..${formatScanNumber(maxFraction)}`;
  const whole = Math.round(pct);

  const suggestions: PercentSuggestion[] = [];
  if (isWhole) {
    suggestions.push({
      label: `int ${whole}`,
      type: "U32",
      value: String(whole),
      title: "Integer percentage stored 0..100 (U32; also covers I32 for positive values)",
    });
  }
  suggestions.push({
    label: `float ${fractionRange}`,
    type: "F32",
    value: fractionRange,
    title: "32-bit float stored 0..1; range covers rounding of the displayed percentage",
  });
  suggestions.push({
    label: `double ${fractionRange}`,
    type: "F64",
    value: fractionRange,
    title: "64-bit double stored 0..1; range covers rounding of the displayed percentage",
  });
  if (isWhole) {
    suggestions.push({
      label: `int×100 ${whole * 100}`,
      type: "U32",
      value: String(whole * 100),
      title: "Scaled integer percentage stored 0..10000 (e.g. 3700 = 37%)",
    });
  }
  return suggestions;
});

interface SmartCandidate {
  label: string;
  type: ScannerValueType;
  value: string;
  title: string;
}

const smartCandidates = computed<SmartCandidate[]>(() => {
  if (!NUMERIC_TYPES.includes(valueType.value)) return [];
  const raw = valueText.value.trim();
  if (!raw || raw.includes("..")) return [];
  const hasPercent = raw.endsWith("%");
  const numberText = hasPercent ? raw.slice(0, -1).trim() : raw;
  if (!/^-?(?:\d+\.?\d*|\.\d+)$/.test(numberText)) return [];
  const parsed = Number(numberText);
  if (!Number.isFinite(parsed)) return [];

  const candidates = new Map<string, SmartCandidate>();
  const add = (candidate: SmartCandidate): void => {
    const key = `${candidate.type}|${candidate.value}`;
    if (!candidates.has(key)) candidates.set(key, candidate);
  };

  if (!hasPercent) {
    if (Number.isInteger(parsed) && parsed >= 0 && parsed <= 4294967295) {
      add({
        label: `int ${parsed} (U32)`,
        type: "U32",
        value: String(parsed),
        title: "Raw 32-bit integer value",
      });
    } else if (Number.isInteger(parsed) && parsed < 0 && parsed >= -2147483648) {
      add({
        label: `int ${parsed} (I32)`,
        type: "I32",
        value: String(parsed),
        title: "Raw signed 32-bit integer value",
      });
    }
    add({
      label: `float ${parsed} (F32)`,
      type: "F32",
      value: String(parsed),
      title: "Raw 32-bit float value",
    });
    add({
      label: `double ${parsed} (F64)`,
      type: "F64",
      value: String(parsed),
      title: "Raw 64-bit double value",
    });
  }

  let pct: number | null = null;
  if (hasPercent) {
    if (parsed >= 0 && parsed <= 1000) pct = parsed;
  } else if (parsed >= 0.5 && parsed <= 1000) {
    pct =
      (valueType.value === "F32" || valueType.value === "F64") && parsed <= 1
        ? parsed * 100
        : parsed;
  }
  if (pct !== null && pct >= 0.5 && pct <= 1000) {
    const isWhole = Math.abs(pct - Math.round(pct)) < 1e-9;
    const tolerancePct = isWhole ? 0.5 : 0.05;
    const fractionRange = `${formatScanNumber((pct - tolerancePct) / 100)}..${formatScanNumber((pct + tolerancePct) / 100)}`;
    const whole = Math.round(pct);
    if (isWhole) {
      add({
        label: hasPercent
          ? `int ${whole} (percent 0..100 U32)`
          : `int ${whole} (0..100 U32)`,
        type: "U32",
        value: String(whole),
        title: "Percentage stored as integer 0..100",
      });
    }
    add({
      label: `float ${fractionRange} (percent F32)`,
      type: "F32",
      value: fractionRange,
      title: "Percentage stored as float 0..1 with display-rounding tolerance",
    });
    add({
      label: `double ${fractionRange} (percent F64)`,
      type: "F64",
      value: fractionRange,
      title: "Percentage stored as double 0..1 with display-rounding tolerance",
    });
    if (isWhole) {
      add({
        label: `int×100 ${whole * 100} (scaled U32)`,
        type: "U32",
        value: String(whole * 100),
        title: "Percentage stored as scaled integer 0..10000",
      });
    }
  }

  return Array.from(candidates.values());
});

const canSmartScan = computed(
  () =>
    selectedPid.value !== null &&
    !busy.value &&
    smartCandidates.value.length > 0,
);

function scanCandidate(type: ScannerValueType, value: string): void {
  valueType.value = type;
  valueText.value = value;
  void scan();
}

function primaryScan(): void {
  if (canSmartScan.value) {
    void smartScan();
  } else {
    void scan();
  }
}

const canScan = computed(
  () =>
    selectedPid.value !== null &&
    valueText.value.trim().length > 0 &&
    !busy.value,
);

const canRefine = computed(() => {
  if (busy.value) return false;
  if (compare.value === "Exact" && exactValue.value.trim().length === 0) return false;
  if (smartGroups.value.length > 0) {
    return smartGroups.value.some(
      (group) =>
        group.hitCount > 0 && NUMERIC_TYPES.includes(group.valueType as ScannerValueType),
    );
  }
  return sessionId.value !== null && hitCount.value > 0;
});

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function newOperationId(): string {
  opCounter += 1;
  return `${Date.now().toString(36)}-${opCounter.toString(36)}-${Math.random()
    .toString(36)
    .slice(2, 8)}`;
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  const units = ["KiB", "MiB", "GiB", "TiB"];
  let value = bytes;
  let unit = -1;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value.toFixed(value >= 10 ? 0 : 1)} ${units[unit]}`;
}

function displayProcess(p: ScannerProcess): string {
  const label =
    p.kind === "game"
      ? "[likely game] "
      : p.kind === "launcher"
        ? "[launcher/helper] "
        : "";
  const shownName = p.displayName || p.name;
  const alias =
    p.displayName && p.displayName !== p.name ? ` (${p.name})` : "";
  const base = `${label}${shownName}  ·  pid ${p.pid}${alias}`;
  return p.cmdline ? `${base}  ·  ${shorten(p.cmdline, 100)}` : base;
}

async function loadProcesses(silent = false): Promise<void> {
  if (!silent) attachError.value = "";
  try {
    const response = await call<{ processes: ScannerProcess[] }>(
      "scanner.processes",
    );
    processes.value = response.processes;
    if (
      selectedPid.value !== null &&
      !processes.value.some((p) => p.pid === selectedPid.value)
    ) {
      selectedPid.value = null;
    }
  } catch (error) {
    if (!silent) attachError.value = errorMessage(error);
  }
}

async function attach(): Promise<void> {
  if (selectedPid.value === null) return;
  attachBusy.value = true;
  attachError.value = "";
  try {
    attached.value = await call<ScannerProcessSummary>("scanner.attach", {
      pid: selectedPid.value,
    });
    clearResults();
  } catch (error) {
    attached.value = null;
    attachError.value = errorMessage(error);
  } finally {
    attachBusy.value = false;
  }
}

function collectSessionIds(): string[] {
  const ids = new Set<string>();
  if (sessionId.value) ids.add(sessionId.value);
  for (const group of smartGroups.value) ids.add(group.sessionId);
  return Array.from(ids);
}

function releaseSessionIds(ids: string[]): void {
  for (const id of new Set(ids)) {
    void call("scanner.release", { sessionId: id }).catch(() => undefined);
  }
}

function clearResults(): void {
  const ids = collectSessionIds();
  sessionId.value = null;
  hits.value = [];
  hitCount.value = 0;
  truncated.value = false;
  initialTruncated.value = false;
  historyDepth.value = 0;
  elapsedMs.value = null;
  progress.value = null;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  smartGroups.value = [];
  activeSmartIndex.value = -1;
  compare.value = "Changed";
  exactValue.value = "";
  releaseSessionIds(ids);
}

function diffChangedAddresses(
  previous: Map<string, string>,
  nextHits: ScannerHit[],
): Record<string, boolean> {
  const changed: Record<string, boolean> = {};
  for (const hit of nextHits) {
    const oldValue = previous.get(hit.address);
    if (oldValue !== undefined && oldValue !== hit.value) {
      changed[hit.address] = true;
    }
  }
  return changed;
}

function loadSmartGroupIntoView(index: number): void {
  const group = smartGroups.value[index];
  if (!group) return;
  activeSmartIndex.value = index;
  sessionId.value = group.sessionId;
  scanPid.value = group.pid;
  scanValueType.value = group.valueType;
  if (group.scope === "AllReadable" || group.scope === "WritableOnly") {
    scanScope.value = group.scope;
  }
  hits.value = group.hits;
  hitCount.value = group.hitCount;
  truncated.value = group.truncated;
  initialTruncated.value = group.initialTruncated ?? false;
  scanMaxResults.value = group.maxResults ?? maxResults.value;
  historyDepth.value = group.historyDepth ?? 0;
  elapsedMs.value = group.elapsedMs;
  changedAddresses.value = group.changedAddresses ?? {};
  if (group.value !== undefined) {
    if (historyDepth.value === 0 || compare.value === "Exact") {
      exactValue.value = group.value;
    }
  }
}

function setSmartGroupResponse(
  index: number,
  response: ScannerScanResponse,
  changed?: Record<string, boolean>,
): void {
  const current = smartGroups.value[index];
  if (!current) return;
  smartGroups.value[index] = {
    ...response,
    label: current.label,
    changedAddresses: changed ?? current.changedAddresses ?? {},
  };
}

function selectSmartGroup(index: number): void {
  if (busy.value) return;
  scanError.value = "";
  refreshError.value = "";
  loadSmartGroupIntoView(index);
}

async function scan(): Promise<void> {
  if (!canScan.value || selectedPid.value === null) return;
  scanBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  progress.value = null;
  const opId = newOperationId();
  operationId.value = opId;

  try {
    const response = await call<ScannerScanResponse>("scanner.scan", {
      pid: selectedPid.value,
      valueType: valueType.value,
      value: normalizeScanValue(valueText.value, valueType.value),
      maxResults: Math.max(1, Math.min(100000, Math.round(maxResults.value))),
      scope: scanScope.value,
      operationId: opId,
    });
    const oldIds = collectSessionIds();
    smartGroups.value = [];
    activeSmartIndex.value = -1;
    releaseSessionIds(oldIds);
    applyResponse(response);
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    scanBusy.value = false;
  }
}

async function smartScan(): Promise<void> {
  if (!canSmartScan.value || selectedPid.value === null) return;
  const candidates = smartCandidates.value;
  if (!candidates.length) return;

  smartScanBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  progress.value = null;
  const opId = newOperationId();
  operationId.value = opId;

  try {
    const payloadCandidates: ScannerMultiScanCandidate[] = candidates.map(
      (candidate) => ({
        label: candidate.label,
        valueType: candidate.type,
        value: candidate.value,
      }),
    );
    const response = await call<ScannerMultiScanResponse>(
      "scanner.multiScan",
      {
        pid: selectedPid.value,
        candidates: payloadCandidates,
        maxResults: Math.max(1, Math.min(100000, Math.round(maxResults.value))),
        scope: scanScope.value,
        operationId: opId,
      },
    );

    const oldIds = collectSessionIds();
    releaseSessionIds(oldIds);
    smartGroups.value = response.groups.map((group) => ({
      ...group,
      changedAddresses: {},
    }));
    const firstWithHits = smartGroups.value.findIndex((group) => group.hitCount > 0);
    activeSmartIndex.value =
      firstWithHits >= 0 ? firstWithHits : smartGroups.value.length ? 0 : -1;
    if (activeSmartIndex.value >= 0) {
      loadSmartGroupIntoView(activeSmartIndex.value);
    }
    refreshNotice.value =
      `Smart scan ran ${response.groups.length} candidate encoding` +
      `${response.groups.length === 1 ? "" : "s"} in ${response.elapsedMs} ms. ` +
      "Change the value in-game, then press Refresh values: every candidate group is refreshed and groups with changed hits are highlighted. " +
      "Quick refine buttons apply across all groups; click a group card to inspect its hits.";
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    smartScanBusy.value = false;
  }
}

async function refineAllGroups(): Promise<void> {
  if (refineBusy.value || smartGroups.value.length === 0) return;
  refineBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  progress.value = null;

  let updated = 0;
  let surviving = 0;
  let firstError = "";
  try {
    for (let i = 0; i < smartGroups.value.length; i++) {
      const group = smartGroups.value[i];
      if (!group || group.hitCount === 0) continue;
      try {
        const response = await call<ScannerScanResponse>("scanner.refine", {
          sessionId: group.sessionId,
          compare: compare.value,
          value: compare.value === "Exact" ? exactValue.value.trim() : undefined,
        });
        setSmartGroupResponse(i, response, {});
        updated++;
        if (response.hitCount > 0) surviving++;
      } catch (error) {
        if (!firstError) firstError = errorMessage(error);
      }
    }

    if (smartGroups.value.length > 0) {
      const current = smartGroups.value[activeSmartIndex.value];
      if (!current || current.hitCount === 0) {
        const firstWithHits = smartGroups.value.findIndex((group) => group.hitCount > 0);
        activeSmartIndex.value =
          firstWithHits >= 0
            ? firstWithHits
            : Math.max(0, Math.min(activeSmartIndex.value, smartGroups.value.length - 1));
      }
      loadSmartGroupIntoView(activeSmartIndex.value);
    }
    refreshNotice.value = `Refined ${updated} candidate group${updated === 1 ? "" : "s"} with ${compare.value}: ${surviving} group${surviving === 1 ? "" : "s"} still have hits.`;
    if (firstError) scanError.value = firstError;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    refineBusy.value = false;
  }
}

async function refreshAllGroups(): Promise<void> {
  if (refreshBusy.value || smartGroups.value.length === 0) return;
  refreshBusy.value = true;
  refreshNotice.value = "";
  refreshError.value = "";
  scanError.value = "";
  progress.value = null;
  changedAddresses.value = {};

  let updated = 0;
  let changedGroups = 0;
  let changedTotal = 0;
  let unreadableTotal = 0;
  try {
    for (let i = 0; i < smartGroups.value.length; i++) {
      const group = smartGroups.value[i];
      if (
        !group ||
        group.hitCount === 0 ||
        !NUMERIC_TYPES.includes(group.valueType as ScannerValueType)
      ) {
        continue;
      }
      const previousValues = new Map<string, string>();
      for (const hit of group.hits) previousValues.set(hit.address, hit.value);
      const response = await call<ScannerScanResponse>(
        "scanner.refreshValues",
        { sessionId: group.sessionId },
      );
      const changed = diffChangedAddresses(previousValues, response.hits);
      setSmartGroupResponse(i, response, changed);
      updated++;
      const groupChanged = response.changedCount ?? 0;
      if (groupChanged > 0) changedGroups++;
      changedTotal += groupChanged;
      unreadableTotal += response.unreadableCount ?? 0;
    }

    const changedIndex = smartGroups.value.findIndex(
      (group) => (group.changedCount ?? 0) > 0,
    );
    if (changedIndex >= 0) {
      activeSmartIndex.value = changedIndex;
    } else if (
      activeSmartIndex.value < 0 ||
      !smartGroups.value[activeSmartIndex.value]
    ) {
      activeSmartIndex.value = smartGroups.value.length ? 0 : -1;
    }
    if (activeSmartIndex.value >= 0) {
      loadSmartGroupIntoView(activeSmartIndex.value);
    }

    const focus = activeSmartGroup.value;
    refreshNotice.value =
      changedGroups > 0
        ? `Refreshed ${updated} candidate group${updated === 1 ? "" : "s"}: ${changedTotal} value${changedTotal === 1 ? "" : "s"} changed in ${changedGroups} group${changedGroups === 1 ? "" : "s"}` +
          `${unreadableTotal ? `, ${unreadableTotal} unreadable` : ""}. ` +
          (focus
            ? `Focused "${focus.label}" — inspect its hits or click Changed / Increased to refine all groups.`
            : "")
        : `Refreshed ${updated} candidate group${updated === 1 ? "" : "s"}: no candidate values changed. ` +
          "Confirm you attached to Go Next.x86_64, change the value in-game after the scan, then press Refresh values again (or rescan for a rarer value).";
  } catch (error) {
    refreshError.value = errorMessage(error);
  } finally {
    refreshBusy.value = false;
  }
}

async function undoAllGroups(): Promise<void> {
  if (undoBusy.value || smartGroups.value.length === 0) return;
  undoBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  let undone = 0;
  try {
    for (let i = 0; i < smartGroups.value.length; i++) {
      const group = smartGroups.value[i];
      if (!group || (group.historyDepth ?? 0) === 0) continue;
      const response = await call<ScannerScanResponse>(
        "scanner.undoRefine",
        { sessionId: group.sessionId },
      );
      setSmartGroupResponse(i, response, {});
      undone++;
    }
    if (smartGroups.value.length > 0) {
      if (
        activeSmartIndex.value < 0 ||
        !smartGroups.value[activeSmartIndex.value]
      ) {
        activeSmartIndex.value = 0;
      }
      loadSmartGroupIntoView(activeSmartIndex.value);
    }
    refreshNotice.value = `Undid the last refine in ${undone} candidate group${undone === 1 ? "" : "s"}.`;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    undoBusy.value = false;
  }
}

async function refine(overrideCompare?: ScannerCompare): Promise<void> {
  if (overrideCompare) compare.value = overrideCompare;
  if (smartGroups.value.length > 0) {
    if (compare.value === "Exact" && exactValue.value.trim().length === 0) return;
    await refineAllGroups();
    return;
  }
  if (!canRefine.value || !sessionId.value) return;
  refineBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  progress.value = null;
  const opId = newOperationId();
  operationId.value = opId;

  try {
    const response = await call<ScannerScanResponse>("scanner.refine", {
      sessionId: sessionId.value,
      compare: compare.value,
      value: compare.value === "Exact" ? exactValue.value.trim() : undefined,
      operationId: opId,
    });
    applyResponse(response);
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    refineBusy.value = false;
  }
}

async function refreshValues(): Promise<void> {
  if (smartGroups.value.length > 0) {
    await refreshAllGroups();
    return;
  }
  if (!canRefresh.value || !sessionId.value) return;
  refreshBusy.value = true;
  refreshNotice.value = "";
  refreshError.value = "";
  scanError.value = "";
  progress.value = null;
  changedAddresses.value = {};
  const previousValues = new Map<string, string>();
  for (const hit of hits.value) previousValues.set(hit.address, hit.value);
  const opId = newOperationId();
  operationId.value = opId;

  try {
    const response = await call<ScannerScanResponse>(
      "scanner.refreshValues",
      { sessionId: sessionId.value, operationId: opId },
    );
    applyResponse(response);
    const changed: Record<string, boolean> = {};
    for (const hit of response.hits) {
      const previous = previousValues.get(hit.address);
      if (previous !== undefined && previous !== hit.value) {
        changed[hit.address] = true;
      }
    }
    changedAddresses.value = changed;
    const changedCount = response.changedCount ?? 0;
    refreshNotice.value =
      `Re-read ${response.hitCount} live hit${response.hitCount === 1 ? "" : "s"}: ` +
      `${changedCount} changed, ${response.unreadableCount ?? 0} unreadable. ` +
      "Changed rows are highlighted; refine with Changed / Increased / Decreased to narrow.";
  } catch (error) {
    refreshError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    refreshBusy.value = false;
  }
}

async function undoRefine(): Promise<void> {
  if (smartGroups.value.length > 0) {
    await undoAllGroups();
    return;
  }
  if (!canUndoRefine.value || !sessionId.value) return;
  undoBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  progress.value = null;

  try {
    const response = await call<ScannerScanResponse>(
      "scanner.undoRefine",
      { sessionId: sessionId.value },
    );
    applyResponse(response);
    refreshNotice.value = `Undid the last refine (${response.hitCount} hit${response.hitCount === 1 ? "" : "s"} restored).`;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    undoBusy.value = false;
  }
}

function applyResponse(response: ScannerScanResponse): void {
  const previousSession = sessionId.value;
  if (previousSession && previousSession !== response.sessionId) {
    void call("scanner.release", { sessionId: previousSession }).catch(
      () => undefined,
    );
  }
  sessionId.value = response.sessionId;
  scanPid.value = response.pid;
  scanValueType.value = response.valueType;
  if (response.scope === "AllReadable" || response.scope === "WritableOnly") {
    scanScope.value = response.scope;
  }
  hits.value = response.hits;
  hitCount.value = response.hitCount;
  truncated.value = response.truncated;
  initialTruncated.value = response.initialTruncated ?? false;
  scanMaxResults.value = response.maxResults ?? maxResults.value;
  historyDepth.value = response.historyDepth ?? 0;
  elapsedMs.value = response.elapsedMs;
  if (response.value !== undefined) {
    if (historyDepth.value === 0 || compare.value === "Exact") {
      exactValue.value = response.value;
    }
  }
}

async function addWatch(hit: ScannerHit): Promise<void> {
  if (scanPid.value === null) return;
  watchError.value = "";
  watchNotice.value = "";
  try {
    await call("watch.add", {
      pid: scanPid.value,
      address: hit.address,
      valueType: scanValueType.value,
      notes: "",
    });
    watchNotice.value = `Added ${hit.address} to the Watchlist tab.`;
  } catch (error) {
    watchError.value = errorMessage(error);
  }
}

function pointerFromHit(hit: ScannerHit): void {
  pointerTarget.value = hit.address;
  void runPointerScan();
}

async function runPointerScan(): Promise<void> {
  if (scanPid.value === null) {
    pointerError.value = "Scan a process first, then pick a target address.";
    return;
  }
  if (!pointerTarget.value.trim()) {
    pointerError.value = "Enter a target address.";
    return;
  }
  pointerBusy.value = true;
  pointerError.value = "";
  progress.value = null;
  pointerResult.value = null;
  const opId = newOperationId();
  operationId.value = opId;

  try {
    pointerResult.value = await call<PointerScanResponse>(
      "scanner.pointerScan",
      {
        pid: scanPid.value,
        targetAddress: pointerTarget.value.trim(),
        maxDepth: Math.max(1, Math.min(8, Math.round(pointerDepth.value))),
        maxResults: Math.max(
          1,
          Math.min(500, Math.round(pointerMaxResults.value)),
        ),
        operationId: opId,
      },
    );
  } catch (error) {
    pointerError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    pointerBusy.value = false;
  }
}

function formatSnapshotTime(iso: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime())
    ? iso
    : date.toLocaleString([], {
        month: "short",
        day: "numeric",
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
      });
}

function snapshotLabelText(snapshot: SnapshotInfo): string {
  return `${snapshot.label} · ${snapshot.valueType} · ${snapshot.entryCount} entries · ${formatSnapshotTime(snapshot.savedAtUtc)}`;
}

async function loadSnapshots(): Promise<void> {
  try {
    const response = await call<SnapshotListResponse>(
      "scanner.snapshot.list",
    );
    snapshots.value = response.snapshots;
    if (snapshotA.value && !snapshots.value.some((s) => s.id === snapshotA.value)) {
      snapshotA.value = "";
    }
    if (snapshotB.value && !snapshots.value.some((s) => s.id === snapshotB.value)) {
      snapshotB.value = "";
    }
  } catch (error) {
    snapshotError.value = errorMessage(error);
  }
}

async function saveSnapshot(): Promise<void> {
  if (!sessionId.value) return;
  snapshotBusy.value = true;
  snapshotError.value = "";
  snapshotNotice.value = "";
  try {
    const response = await call<SnapshotSaveResponse>(
      "scanner.snapshot.save",
      {
        sessionId: sessionId.value,
        label: snapshotLabel.value.trim() || undefined,
      },
    );
    snapshotNotice.value = `Saved '${response.snapshot.label}' (${response.snapshot.entryCount} entries).`;
    snapshotLabel.value = "";
    await loadSnapshots();
    if (!snapshotA.value) snapshotA.value = response.snapshot.id;
  } catch (error) {
    snapshotError.value = errorMessage(error);
  } finally {
    snapshotBusy.value = false;
  }
}

async function deleteSnapshot(id: string): Promise<void> {
  snapshotBusy.value = true;
  snapshotError.value = "";
  snapshotNotice.value = "";
  try {
    await call("scanner.snapshot.delete", { id });
    await loadSnapshots();
    if (snapshotA.value === id) snapshotA.value = "";
    if (snapshotB.value === id) snapshotB.value = "";
    if (diffResult.value?.a.id === id || diffResult.value?.b.id === id) {
      diffResult.value = null;
    }
  } catch (error) {
    snapshotError.value = errorMessage(error);
  } finally {
    snapshotBusy.value = false;
  }
}

async function diffSnapshots(): Promise<void> {
  if (!snapshotA.value || !snapshotB.value) {
    diffError.value = "Pick two snapshots to compare.";
    return;
  }
  if (snapshotA.value === snapshotB.value) {
    diffError.value = "Pick two different snapshots.";
    return;
  }
  diffBusy.value = true;
  diffError.value = "";
  try {
    diffResult.value = await call<SnapshotDiffResponse>(
      "scanner.snapshot.diff",
      { a: snapshotA.value, b: snapshotB.value },
    );
  } catch (error) {
    diffError.value = errorMessage(error);
  } finally {
    diffBusy.value = false;
  }
}

async function cancelOperation(): Promise<void> {
  const opId = operationId.value;
  if (!opId) return;
  try {
    await call("scanner.cancel", { operationId: opId });
  } catch (error) {
    scanError.value = errorMessage(error);
  }
}

async function loadMore(): Promise<void> {
  if (smartGroups.value.length > 0) {
    const index = activeSmartIndex.value;
    const group = smartGroups.value[index];
    if (!group || group.hits.length >= group.hitCount) return;
    pageBusy.value = true;
    try {
      const page = await call<ScannerPageResponse>("scanner.page", {
        sessionId: group.sessionId,
        offset: group.hits.length,
        limit: 500,
      });
      smartGroups.value[index] = {
        ...group,
        hits: [...group.hits, ...page.hits],
        hitCount: page.total,
        truncated: page.truncated,
      };
      loadSmartGroupIntoView(index);
    } catch (error) {
      scanError.value = errorMessage(error);
    } finally {
      pageBusy.value = false;
    }
    return;
  }
  if (!sessionId.value || hits.value.length >= hitCount.value) return;
  pageBusy.value = true;
  try {
    const page = await call<ScannerPageResponse>("scanner.page", {
      sessionId: sessionId.value,
      offset: hits.value.length,
      limit: 500,
    });
    hits.value = [...hits.value, ...page.hits];
    hitCount.value = page.total;
    truncated.value = page.truncated;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    pageBusy.value = false;
  }
}

onMounted(async () => {
  try {
    unlistenProgress = await onEvent<ScannerProgressEvent>(
      "scanner.progress",
      (payload) => {
        if (operationId.value && payload.operationId === operationId.value) {
          progress.value = payload;
        }
      },
    );
  } catch {
    // Progress events are best-effort; scanning still reports completion.
  }

  await Promise.all([loadProcesses(), loadSnapshots()]);
  refreshTimer = window.setInterval(() => {
    if (
      nav.activeView === "scanner" &&
      !busy.value &&
      document.visibilityState === "visible"
    ) {
      void loadProcesses(true);
    }
  }, 5000);
});

onBeforeUnmount(() => {
  if (refreshTimer !== null) {
    window.clearInterval(refreshTimer);
    refreshTimer = null;
  }
  unlistenProgress?.();
  unlistenProgress = null;
  if (operationId.value) {
    void call("scanner.cancel", { operationId: operationId.value }).catch(
      () => undefined,
    );
  }
  releaseSessionIds(collectSessionIds());
});
</script>

<template>
  <section class="scanner">
    <header class="view-intro">
      <p class="eyebrow">M1/M2 · memory scanner</p>
      <h2>Process memory scanner</h2>
      <p class="lede">
        Attach to a local Linux process, then find values without guessing the
        storage type: <strong>Smart scan</strong> tries all plausible encodings
        of your displayed value at once (int, float/double, percentage ranges,
        scaled int), and <strong>Refresh values</strong> / quick refine act across
        every candidate group so the real representation reveals itself. Regular
        typed/string/pattern scans, ranges and undo remain available.
      </p>
    </header>

    <div class="scanner-grid">
      <article class="card">
        <div class="card-head">
          <h3>1 · Process</h3>
          <button class="ghost" :disabled="busy" @click="loadProcesses()">
            Refresh list
          </button>
        </div>

        <label class="field" for="process-filter">Filter</label>
        <input
          id="process-filter"
          v-model="processFilter"
          type="text"
          placeholder="game name, executable, command line or pid"
          spellcheck="false"
        />
        <label class="toggle-row">
          <input v-model="showLaunchers" type="checkbox" />
          <span>
            Show launcher helpers
            <span v-if="hiddenLauncherCount" class="muted">
              ({{ hiddenLauncherCount }} hidden matching — Steam reaper,
              pressure-vessel, srt-bwrap, …)
            </span>
          </span>
        </label>

        <label class="field select-field" for="process-select">Process</label>
        <select id="process-select" v-model="selectedPid" size="8">
          <option
            v-for="proc in filteredProcesses"
            :key="proc.pid"
            :value="proc.pid"
            :title="proc.cmdline || proc.name"
          >
            {{ displayProcess(proc) }}
          </option>
        </select>

        <p v-if="selectedProcess" class="muted selected-process">
          Selected: <strong>{{ selectedProcess.displayName || selectedProcess.name }}</strong>
          <template v-if="selectedProcess.displayName && selectedProcess.displayName !== selectedProcess.name">
            ({{ selectedProcess.name }})
          </template>
          · pid {{ selectedProcess.pid }}
        </p>

        <p class="muted hint">
          Game running but missing? Press Refresh (the list auto-refreshes every
          5s). Likely game processes are sorted to the top; Steam/Proton
          launcher helpers (<code>reaper</code>, pressure-vessel, srt-bwrap, …)
          are hidden by default because their command lines also contain the game
          path — tick <strong>Show launcher helpers</strong> if you need them.
          Filtering matches display name, executable, command line and pid. If
          scans report permission denied on Linux, run
          <code>sudo sysctl kernel.yama.ptrace_scope=0</code> (or grant
          <code>CAP_SYS_PTRACE</code>).
        </p>

        <div class="actions">
          <button
            class="primary"
            :disabled="selectedPid === null || busy"
            @click="attach"
          >
            {{ attachBusy ? "Attaching…" : "Attach" }}
          </button>
          <span v-if="attached" class="ok summary-line">
            {{ attachedProcess?.displayName || attached.name }}<template
              v-if="attachedProcess && attachedProcess.displayName && attachedProcess.displayName !== attached.name"
            > ({{ attached.name }})</template>
            · {{ attached.readableRegions }} readable regions
            · {{ formatBytes(attached.readableBytes) }}
          </span>
        </div>
        <p v-if="attached && attached.canReadMemory === false" class="error">
          Memory reads appear blocked for this process; scans may fail until
          permissions are fixed (see hint above).
        </p>
        <p v-if="attachError" class="error">{{ attachError }}</p>
      </article>

      <article class="card">
        <div class="card-head">
          <h3>2 · Scan</h3>
          <button
            v-if="sessionId"
            class="ghost"
            :disabled="busy"
            @click="clearResults"
          >
            Clear results
          </button>
        </div>

        <div class="scan-inputs">
          <div>
            <label class="field" for="value-type">Value type</label>
            <select id="value-type" v-model="valueType" :disabled="busy">
              <option v-for="type in VALUE_TYPES" :key="type" :value="type">
                {{ type }}
              </option>
            </select>
          </div>
          <div>
            <label class="field" for="scan-scope">Memory scope</label>
            <select id="scan-scope" v-model="scanScope" :disabled="busy">
              <option value="WritableOnly">Writable only (recommended)</option>
              <option value="AllReadable">All readable memory</option>
            </select>
          </div>
          <div class="grow">
            <label class="field" for="value-text">Value</label>
            <input
              id="value-text"
              v-model="valueText"
              type="text"
              :placeholder="valuePlaceholder"
              :disabled="busy"
              spellcheck="false"
              @keyup.enter="primaryScan()"
            />
          </div>
          <div class="max-results">
            <label class="field" for="max-results">Max hits</label>
            <input
              id="max-results"
              v-model.number="maxResults"
              type="number"
              min="1"
              max="100000"
              :disabled="busy"
            />
          </div>
        </div>
        <div v-if="percentSuggestions.length" class="percent-helper">
          <span class="muted quick-label">
            If {{ valueText.trim() }} means that percentage, try:
          </span>
          <button
            v-for="suggestion in percentSuggestions"
            :key="suggestion.label"
            class="small ghost"
            :disabled="busy"
            :title="suggestion.title"
            @click="scanCandidate(suggestion.type, suggestion.value)"
          >
            {{ suggestion.label }}
          </button>
        </div>
        <p class="muted hint">
          <strong>Writable only</strong> scans heap/stack/data and skips code and
          read-only data, which removes most false hits for mutable values like
          health, ammo, gold or timers. Switch to <strong>All readable memory</strong>
          for string constants/byte patterns that live in read-only sections.
          Numeric values accept a plain number, <strong>percent syntax</strong>
          (<code>37%</code> → int <code>37</code> or float <code>0.37</code>
          depending on type), or an inclusive <strong>range</strong>
          (<code>36.5..37.5</code>) for rounded/sliding values.
          <strong>Max hits</strong> defaults to 50,000: common values (like 35)
          can match many addresses, and anything beyond the cap is dropped
          before refine, so raise it to 100,000 if a scan reports truncation.
        </p>

        <div class="actions">
          <button
            v-if="isNumericInputType"
            class="primary"
            :disabled="!canSmartScan"
            :title="smartCandidates.length
              ? `Run these candidate scans together: ${smartCandidates.map((c) => c.label).join(', ')}`
              : 'Enter a plain value or percentage (clear min..max ranges) to use Smart scan'"
            @click="smartScan"
          >
            {{ smartScanBusy
              ? "Smart scanning…"
              : `Smart scan${smartCandidates.length ? ` (${smartCandidates.length} encoding${smartCandidates.length === 1 ? "" : "s"})` : ""}` }}
          </button>
          <button
            :class="isNumericInputType ? 'ghost' : 'primary'"
            :disabled="!canScan"
            @click="scan"
          >
            {{ scanBusy
              ? "Scanning…"
              : isNumericInputType
                ? "Scan current type only"
                : "Scan memory" }}
          </button>
          <button
            v-if="operationId"
            class="ghost danger"
            @click="cancelOperation"
          >
            Cancel
          </button>
          <span v-if="elapsedMs !== null" class="muted">
            {{ hitCount }} hit{{ hitCount === 1 ? "" : "s" }} ·
            {{ truncated ? "capped (truncated) · " : "" }}{{ elapsedMs }} ms
          </span>
        </div>

        <div v-if="progress" class="progress">
          <div class="progress-track">
            <div
              class="progress-fill"
              :style="{ width: `${progressPercent}%` }"
            ></div>
          </div>
          <span class="progress-label">
            {{ progress.kind }}<template v-if="progress.label"> · {{ progress.label }}</template>
            · {{ progressPercent }}% · {{ progress.hitCount }} hits ·
            {{ formatBytes(progress.workDone) }} /
            {{ formatBytes(progress.workTotal) }}
          </span>
        </div>

        <p v-if="scanError" class="error">{{ scanError }}</p>

        <div v-if="sessionId" class="refine-box">
          <div class="refine-head">
            <h4>3 · Refine</h4>
            <button
              class="ghost small"
              :disabled="!canUndoRefine"
              @click="undoRefine"
            >
              {{ undoBusy
                ? "Undoing…"
                : smartGroups.length
                  ? "Undo refine all groups"
                  : `Undo refine${historyDepth ? ` (${historyDepth})` : ""}` }}
            </button>
          </div>
          <p class="muted hint refine-tip">
            Change the value in-game → click <strong>Refresh values</strong> in
            Results to see which addresses moved → use a quick refine button to
            keep only candidates that changed, stayed the same, rose, or fell.
            For a known new value, choose <strong>Exact</strong> and press
            <strong>Refine hits</strong>. <strong>Undo refine</strong> steps back.
            <template v-if="smartGroups.length">
              With <strong>Smart scan</strong>, Refresh and quick refine apply
              across every candidate encoding group; the group whose hits change
              is the correct storage type.
            </template>
          </p>
          <div class="quick-refine">
            <span class="muted quick-label">Quick refine:</span>
            <button
              class="ghost small"
              :disabled="!canQuickRefine"
              @click="refine('Changed')"
            >
              Changed
            </button>
            <button
              class="ghost small"
              :disabled="!canQuickRefine"
              @click="refine('Unchanged')"
            >
              Unchanged
            </button>
            <button
              class="ghost small"
              :disabled="!canQuickRefine"
              @click="refine('Increased')"
            >
              Increased
            </button>
            <button
              class="ghost small"
              :disabled="!canQuickRefine"
              @click="refine('Decreased')"
            >
              Decreased
            </button>
            <span v-if="!isNumericSession" class="muted quick-note">
              quick filters need a numeric scan; use Exact for strings/patterns
            </span>
          </div>
          <div class="scan-inputs">
            <div>
              <label class="field" for="compare-mode">Compare mode</label>
              <select id="compare-mode" v-model="compare" :disabled="busy">
                <option
                  v-for="mode in COMPARE_MODES"
                  :key="mode"
                  :value="mode"
                >
                  {{ mode }}
                </option>
              </select>
            </div>
            <div v-if="compare === 'Exact'" class="grow">
              <label class="field" for="exact-value">New exact value</label>
              <input
                id="exact-value"
                v-model="exactValue"
                type="text"
                :disabled="busy"
                spellcheck="false"
                @keyup.enter="refine()"
              />
            </div>
            <div class="refine-action">
              <button
                class="primary"
                :disabled="!canRefine"
                @click="refine()"
              >
                {{ refineBusy ? "Refining…" : "Refine hits" }}
              </button>
            </div>
          </div>
        </div>
      </article>

      <article class="card results-card">
        <div class="card-head">
          <h3>Results</h3>
          <div class="result-head-right">
            <span v-if="sessionId" class="muted">
              <template v-if="scannedProcess">
                {{ scannedProcess.displayName || scannedProcess.name }} (pid {{ scannedProcess.pid }}) ·
              </template>
              showing {{ hits.length }} of {{ hitCount }}
              <template v-if="historyDepth">
                · {{ historyDepth }} refine step{{ historyDepth === 1 ? "" : "s" }} in history
              </template>
            </span>
            <button
              class="ghost small"
              :disabled="!canRefresh"
              title="Re-read live values for every hit and highlight addresses that changed since the last scan/refine"
              @click="refreshValues"
            >
              {{ refreshBusy ? "Refreshing…" : "Refresh values" }}
            </button>
          </div>
        </div>

        <div v-if="smartGroups.length" class="smart-groups">
          <div class="smart-groups-head">
            <strong>
              Candidate encodings ({{ smartGroups.length }})
              <template v-if="activeSmartGroup">
                · active: <span class="mono">{{ activeSmartGroup.label }}</span>
              </template>
            </strong>
            <span class="muted">
              Refresh and quick refine apply to all groups; click one to inspect.
            </span>
          </div>
          <div class="smart-group-grid">
            <button
              v-for="(group, index) in smartGroups"
              :key="group.sessionId"
              class="smart-group-card"
              :class="{ active: index === activeSmartIndex, empty: group.hitCount === 0 }"
              :disabled="busy"
              @click="selectSmartGroup(index)"
            >
              <span class="smart-group-label">{{ group.label }}</span>
              <span class="smart-group-meta">
                {{ group.hitCount }} hit{{ group.hitCount === 1 ? "" : "s" }}
                <template v-if="(group.changedCount ?? 0) > 0">
                  · <strong class="group-changed">{{ group.changedCount }} changed</strong>
                </template>
                <template v-if="(group.historyDepth ?? 0) > 0">
                  · undo {{ group.historyDepth }}
                </template>
              </span>
            </button>
          </div>
        </div>

        <p v-if="scannedProcess?.kind === 'launcher'" class="warn-banner">
          <strong>You scanned a launcher helper ({{ scannedProcess.name }}), not the game.</strong>
          Its memory does not change when the game's gold/health values change, so
          refining will eliminate every candidate. Switch to the
          <code>[likely game]</code> process, press Attach, and scan again.
        </p>

        <p v-if="truncated || initialTruncated" class="warn-banner">
          <strong>
            {{ initialTruncated ? "Initial scan" : "Last refine" }} was capped at
            {{ scanMaxResults.toLocaleString() }} hits.
          </strong>
          Addresses beyond that cap were never stored, so the real gold/health
          address may be missing and every refine can return 0 results even when
          the value increased. Click <strong>Undo refine</strong>, raise
          <strong>Max hits</strong> to 100,000 (or scan for a rarer value), then
          press <strong>Scan memory</strong> again.
          <button
            class="small ghost"
            :disabled="busy"
            @click="maxResults = 100000"
          >
            Set Max hits to 100,000
          </button>
        </p>

        <p v-if="refreshNotice" class="ok notice">{{ refreshNotice }}</p>
        <p v-if="refreshError" class="error">{{ refreshError }}</p>
        <p v-if="sessionId && hits.length && !isNumericSession" class="muted hint">
          Refresh values and Changed/Unchanged/Increased/Decreased quick
          filters require a numeric scan session; use Exact for strings/patterns.
        </p>

        <div v-if="hits.length" class="table-wrap">
          <table>
            <thead>
              <tr>
                <th>#</th>
                <th>Address</th>
                <th>Region</th>
                <th>Value</th>
                <th>Actions</th>
              </tr>
            </thead>
            <tbody>
              <tr
                v-for="(hit, index) in hits"
                :key="`${hit.address}-${index}`"
                :class="{ 'row-changed': changedAddresses[hit.address] }"
              >
                <td class="muted">{{ index + 1 }}</td>
                <td class="mono">{{ hit.address }}</td>
                <td class="muted region-cell" :title="hit.region || ''">
                  {{ shorten(hit.region || "—", 46) }}
                </td>
                <td class="mono">{{ hit.value }}</td>
                <td class="row-actions">
                  <button
                    class="small ghost"
                    :disabled="busy || scanPid === null"
                    @click="addWatch(hit)"
                  >
                    Watch
                  </button>
                  <button
                    class="small ghost"
                    :disabled="busy || scanPid === null"
                    @click="pointerFromHit(hit)"
                  >
                    Pointers
                  </button>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
        <div v-else-if="sessionId" class="zero-box">
          <h4>{{ smartAllEmpty ? "No candidate encoding matched" : "0 candidates left" }}</h4>
          <p v-if="smartAllEmpty" class="muted">
            None of the Smart scan candidate types/values matched any address.
            Confirm the scanned process is the game, try <strong>All readable
            memory</strong>, raise <strong>Max hits</strong>, or use a different
            displayed value (for example the new value after a change).
          </p>
          <p v-else class="muted">Refining removed every address. The most common causes:</p>
          <ul class="zero-list">
            <li>
              The initial scan hit the <strong>Max hits</strong> cap
              ({{ scanMaxResults.toLocaleString() }}), so the real address was
              never in the list — click <strong>Undo refine</strong>, raise Max
              hits (up to 100,000) and scan again.
            </li>
            <li>
              The scan was attached to the wrong process or a launcher helper
              (the Results header shows which process was scanned).
            </li>
            <li>
              The value uses a different type — try <code>U32</code> or
              <code>I32</code> for integer values, <code>F32</code>/<code>F64</code>
              for floats, or scan for the new known value with <strong>Exact</strong>.
              For a <strong>percentage</strong>, click one of the helper buttons
              under Value (`int`, `float range`, `double range`, `int×100`), or
              enter a range like <code>36.5..37.5</code> if the display is rounded.
            </li>
            <li>
              The value changed by more than expected, the save was reloaded, or
              the game reallocated the object — scan again for the new value.
            </li>
          </ul>
          <div class="actions">
            <button
              v-if="historyDepth > 0"
              class="primary small"
              :disabled="!canUndoRefine"
              @click="undoRefine"
            >
              {{ undoBusy ? "Undoing…" : `Undo last refine (${historyDepth})` }}
            </button>
            <button
              class="ghost small"
              :disabled="busy"
              @click="clearResults"
            >
              Start new scan
            </button>
          </div>
        </div>
        <p v-else class="muted empty">
          No results yet. Attach to a process and run a scan.
        </p>

        <p v-if="watchNotice" class="ok notice">{{ watchNotice }}</p>
        <p v-if="watchError" class="error">{{ watchError }}</p>

        <div v-if="sessionId && hits.length < hitCount" class="actions">
          <button class="ghost" :disabled="pageBusy" @click="loadMore">
            {{ pageBusy ? "Loading…" : `Load more (${hitCount - hits.length} left)` }}
          </button>
        </div>
      </article>

      <article class="card wide-card">
        <div class="card-head">
          <h3>Pointer scan</h3>
        </div>
        <p class="muted">
          Find pointer chains in writable memory that lead to a target address
          (8-byte aligned exact pointers, up to depth 8). Click
          <code>Pointers</code> on a result row to fill the target.
        </p>

        <div class="scan-inputs">
          <div class="grow">
            <label class="field" for="pointer-target">Target address</label>
            <input
              id="pointer-target"
              v-model="pointerTarget"
              type="text"
              placeholder="0x7f..."
              :disabled="busy"
              spellcheck="false"
            />
          </div>
          <div class="small-input">
            <label class="field" for="pointer-depth">Max depth</label>
            <input
              id="pointer-depth"
              v-model.number="pointerDepth"
              type="number"
              min="1"
              max="8"
              :disabled="busy"
            />
          </div>
          <div class="small-input">
            <label class="field" for="pointer-max">Max chains</label>
            <input
              id="pointer-max"
              v-model.number="pointerMaxResults"
              type="number"
              min="1"
              max="500"
              :disabled="busy"
            />
          </div>
          <div class="refine-action">
            <button
              class="primary"
              :disabled="busy || !pointerTarget.trim() || scanPid === null"
              @click="runPointerScan"
            >
              {{ pointerBusy ? "Searching…" : "Find pointers" }}
            </button>
          </div>
          <button
            v-if="pointerBusy && operationId"
            class="ghost danger"
            @click="cancelOperation"
          >
            Cancel
          </button>
        </div>

        <p v-if="pointerError" class="error">{{ pointerError }}</p>
        <div v-if="pointerResult" class="pointer-result">
          <p class="muted">
            {{ pointerResult.chainCount }} chain{{ pointerResult.chainCount === 1 ? "" : "s" }} ·
            {{ pointerResult.elapsedMs }} ms ·
            {{ formatBytes(pointerResult.scannedBytes) }} scanned
          </p>
          <ol v-if="pointerResult.chains.length" class="chain-list">
            <li v-for="(chain, index) in pointerResult.chains" :key="index">
              <div class="mono">
                {{ chain.addresses.join(" → ") }} → {{ chain.target }}
              </div>
              <div class="muted chain-meta">
                depth {{ chain.depth }}<template v-if="chain.baseRegion"> · {{ chain.baseRegion }}</template>
              </div>
            </li>
          </ol>
          <p v-else class="muted">
            No pointer chains found. Try a higher depth or another target.
          </p>
        </div>
      </article>

      <article class="card wide-card">
        <div class="card-head">
          <h3>Snapshots &amp; diff</h3>
          <button class="ghost" :disabled="busy || snapshotBusy" @click="loadSnapshots">
            Refresh snapshots
          </button>
        </div>
        <p class="muted">
          Save the current numeric scan's addresses and live values to a local
          checksummed <code>.gbs</code> file, then diff two snapshots to see
          which addresses changed (for example before/after an action in the
          game).
        </p>

        <div class="scan-inputs">
          <div class="grow">
            <label class="field" for="snapshot-label">Snapshot label</label>
            <input
              id="snapshot-label"
              v-model="snapshotLabel"
              type="text"
              placeholder="e.g. before spending gold"
              :disabled="busy || !canSaveSnapshot"
              spellcheck="false"
              @keyup.enter="saveSnapshot"
            />
          </div>
          <div class="refine-action">
            <button
              class="primary"
              :disabled="!canSaveSnapshot"
              @click="saveSnapshot"
            >
              {{ snapshotBusy ? "Saving…" : "Save snapshot" }}
            </button>
          </div>
        </div>
        <p v-if="!canSaveSnapshot && sessionId" class="muted">
          Snapshot/diff currently requires a numeric scan session.
        </p>
        <p v-if="snapshotNotice" class="ok notice">{{ snapshotNotice }}</p>
        <p v-if="snapshotError" class="error">{{ snapshotError }}</p>

        <template v-if="snapshots.length">
          <div class="snapshot-controls">
            <div>
              <label class="field" for="snapshot-a">Before (A)</label>
              <select id="snapshot-a" v-model="snapshotA" :disabled="busy">
                <option value="">Select snapshot…</option>
                <option v-for="snap in snapshots" :key="snap.id" :value="snap.id">
                  {{ snapshotLabelText(snap) }}
                </option>
              </select>
            </div>
            <div>
              <label class="field" for="snapshot-b">After (B)</label>
              <select id="snapshot-b" v-model="snapshotB" :disabled="busy">
                <option value="">Select snapshot…</option>
                <option v-for="snap in snapshots" :key="snap.id" :value="snap.id">
                  {{ snapshotLabelText(snap) }}
                </option>
              </select>
            </div>
            <div class="refine-action">
              <button
                class="primary"
                :disabled="busy || !snapshotA || !snapshotB || snapshotA === snapshotB"
                @click="diffSnapshots"
              >
                {{ diffBusy ? "Diffing…" : "Diff A → B" }}
              </button>
            </div>
          </div>

          <ul class="snapshot-list">
            <li v-for="snap in snapshots" :key="snap.id">
              <span class="mono snapshot-id">{{ snap.id }}</span>
              <span class="muted">{{ snapshotLabelText(snap) }}</span>
              <button
                class="small ghost danger"
                :disabled="busy"
                @click="deleteSnapshot(snap.id)"
              >
                Delete
              </button>
            </li>
          </ul>
        </template>
        <p v-else class="muted">No snapshots saved yet.</p>

        <p v-if="diffError" class="error">{{ diffError }}</p>
        <div v-if="diffResult" class="diff-result">
          <p class="muted">
            <strong>{{ diffResult.changedCount }}</strong> changed ·
            <strong>{{ diffResult.addedCount }}</strong> added ·
            <strong>{{ diffResult.removedCount }}</strong> removed
            ({{ diffResult.valueType }})
          </p>

          <div v-if="diffResult.changed.length" class="table-wrap">
            <table>
              <thead>
                <tr><th>Changed address</th><th>Old</th><th>New</th></tr>
              </thead>
              <tbody>
                <tr v-for="change in diffResult.changed" :key="change.address">
                  <td class="mono">{{ change.address }}</td>
                  <td class="mono">{{ change.oldValue }}</td>
                  <td class="mono">{{ change.newValue }}</td>
                </tr>
              </tbody>
            </table>
          </div>
          <div v-if="diffResult.added.length" class="table-wrap">
            <table>
              <thead><tr><th>Added address</th><th>Value</th></tr></thead>
              <tbody>
                <tr v-for="entry in diffResult.added" :key="entry.address">
                  <td class="mono">{{ entry.address }}</td>
                  <td class="mono">{{ entry.value }}</td>
                </tr>
              </tbody>
            </table>
          </div>
          <div v-if="diffResult.removed.length" class="table-wrap">
            <table>
              <thead><tr><th>Removed address</th><th>Value</th></tr></thead>
              <tbody>
                <tr v-for="entry in diffResult.removed" :key="entry.address">
                  <td class="mono">{{ entry.address }}</td>
                  <td class="mono">{{ entry.value }}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </div>
      </article>
    </div>
  </section>
</template>

<style scoped>
.scanner {
  display: block;
}

.view-intro {
  margin-bottom: 20px;
}

.view-intro h2 {
  margin: 0 0 8px;
  font-size: clamp(1.5rem, 2.4vw, 1.9rem);
  letter-spacing: -0.02em;
}

.eyebrow {
  margin: 0 0 6px;
  font-size: 0.75rem;
  font-weight: 650;
  letter-spacing: 0.12em;
  text-transform: uppercase;
  color: #4a62b8;
}

.lede {
  max-width: 720px;
  margin: 0;
  color: #52607a;
}

.scanner-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 18px;
}

.results-card {
  grid-column: 1 / -1;
}

.wide-card {
  grid-column: 1 / -1;
}

button.small {
  padding: 5px 9px;
  font-size: 0.78rem;
  border-radius: 7px;
}

.row-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.notice {
  margin: 10px 0 0;
  font-size: 0.86rem;
}

.small-input {
  flex: 0 1 100px;
  min-width: 90px;
}

.pointer-result,
.diff-result {
  margin-top: 14px;
}

.chain-list {
  margin: 8px 0 0;
  padding-left: 20px;
  display: grid;
  gap: 8px;
  max-height: 300px;
  overflow: auto;
}

.chain-list li {
  font-size: 0.82rem;
  overflow-wrap: anywhere;
}

.chain-meta {
  font-size: 0.76rem;
  margin-top: 2px;
}

.snapshot-controls {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: flex-end;
  margin-top: 16px;
}

.snapshot-controls > div {
  flex: 1 1 220px;
  min-width: 0;
}

.snapshot-controls .refine-action {
  flex: 0 0 auto;
}

.snapshot-controls select {
  min-height: 0;
}

.snapshot-list {
  margin: 12px 0 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 6px;
  max-height: 180px;
  overflow: auto;
}

.snapshot-list li {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 6px 9px;
  border: 1px solid rgba(148, 163, 184, 0.28);
  border-radius: 8px;
  font-size: 0.8rem;
}

.snapshot-list li .muted {
  flex: 1 1 auto;
  overflow-wrap: anywhere;
}

.snapshot-id {
  flex: 0 0 auto;
}

.diff-result .table-wrap {
  margin-top: 10px;
  max-height: 260px;
}

.card {
  padding: 20px 22px;
  border: 1px solid rgba(148, 163, 184, 0.32);
  border-radius: 16px;
  background: rgba(255, 255, 255, 0.74);
  box-shadow: 0 14px 40px rgba(30, 41, 59, 0.06);
  backdrop-filter: blur(12px);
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
  font-size: 1.02rem;
  letter-spacing: -0.01em;
}

h4 {
  margin: 0 0 10px;
  font-size: 0.95rem;
}

.field {
  display: block;
  margin: 10px 0 6px;
  font-size: 0.76rem;
  font-weight: 650;
  color: #75839c;
}

.select-field {
  margin-top: 12px;
}

.toggle-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  margin-top: 10px;
  font-size: 0.8rem;
  color: #52607a;
  cursor: pointer;
}

.toggle-row input[type="checkbox"] {
  width: auto;
  margin: 2px 0 0;
  padding: 0;
  flex: 0 0 auto;
}

.selected-process {
  margin: 8px 0 0;
  font-size: 0.8rem;
  overflow-wrap: anywhere;
}

input,
select {
  width: 100%;
  padding: 9px 11px;
  border: 1px solid rgba(148, 163, 184, 0.5);
  border-radius: 9px;
  background: rgba(255, 255, 255, 0.8);
  color: inherit;
  outline: none;
  font: inherit;
}

select[size] {
  padding: 4px;
  min-height: 160px;
}

select[size] option {
  padding: 4px 6px;
  border-radius: 5px;
}

input:focus,
select:focus {
  border-color: #4f6ef7;
  box-shadow: 0 0 0 3px rgba(79, 110, 247, 0.15);
}

button {
  cursor: pointer;
  border: 1px solid transparent;
  border-radius: 9px;
  padding: 8px 14px;
  font-weight: 600;
  font: inherit;
  transition:
    background 0.15s ease,
    border-color 0.15s ease,
    opacity 0.15s ease;
}

button:disabled {
  cursor: not-allowed;
  opacity: 0.5;
}

.primary {
  background: #4f6ef7;
  color: #fff;
}

.primary:hover:not(:disabled) {
  background: #3f5de8;
}

.ghost {
  background: transparent;
  color: inherit;
  border-color: rgba(148, 163, 184, 0.5);
}

.ghost:hover:not(:disabled) {
  border-color: #4f6ef7;
}

.ghost.danger {
  color: #b42318;
  border-color: rgba(180, 35, 24, 0.4);
}

.actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
  margin-top: 14px;
}

.scan-inputs {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: flex-end;
}

.scan-inputs > div {
  min-width: 110px;
  flex: 0 1 auto;
}

.scan-inputs .grow {
  flex: 1 1 180px;
}

.scan-inputs .max-results {
  flex: 0 1 100px;
}

.refine-box {
  margin-top: 18px;
  padding-top: 16px;
  border-top: 1px solid rgba(148, 163, 184, 0.32);
}

.refine-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.refine-head h4 {
  margin: 0;
}

.refine-tip {
  margin-top: 8px;
}

.quick-refine {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin: 10px 0 2px;
}

.percent-helper {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-top: 10px;
  padding: 8px 10px;
  border: 1px solid rgba(79, 110, 247, 0.28);
  border-radius: 9px;
  background: rgba(79, 110, 247, 0.06);
}

.smart-groups {
  margin-top: 10px;
  padding: 10px 12px;
  border: 1px solid rgba(79, 110, 247, 0.28);
  border-radius: 10px;
  background: rgba(79, 110, 247, 0.05);
}

.smart-groups-head {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  justify-content: space-between;
  gap: 8px;
  font-size: 0.84rem;
}

.smart-group-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
  gap: 8px;
  margin-top: 8px;
}

.smart-group-card {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 3px;
  padding: 8px 10px;
  border: 1px solid rgba(148, 163, 184, 0.35);
  border-radius: 9px;
  background: rgba(255, 255, 255, 0.55);
  color: inherit;
  text-align: left;
  font-weight: 500;
}

.smart-group-card:hover:not(:disabled) {
  border-color: #4f6ef7;
}

.smart-group-card.active {
  border-color: #4f6ef7;
  box-shadow: 0 0 0 2px rgba(79, 110, 247, 0.18);
  background: rgba(79, 110, 247, 0.11);
}

.smart-group-card.empty {
  opacity: 0.62;
}

.smart-group-label {
  font-family: "JetBrains Mono", "SFMono-Regular", Consolas, monospace;
  font-size: 0.78rem;
  overflow-wrap: anywhere;
}

.smart-group-meta {
  font-size: 0.74rem;
  color: #62708a;
}

.group-changed {
  color: #087e5d;
}

.quick-label,
.quick-note {
  font-size: 0.78rem;
}

.result-head-right {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 10px;
}

.region-cell {
  max-width: 240px;
  overflow-wrap: anywhere;
  font-size: 0.78rem;
}

.table-wrap tbody tr.row-changed td {
  background: rgba(16, 185, 129, 0.13);
}

.table-wrap tbody tr.row-changed td:first-child {
  box-shadow: inset 3px 0 0 #10b981;
}

.refine-action {
  display: flex;
  align-items: flex-end;
}

.refine-action button {
  margin-top: 22px;
}

.progress {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-top: 14px;
}

.progress-track {
  height: 8px;
  overflow: hidden;
  border-radius: 999px;
  background: rgba(148, 163, 184, 0.28);
}

.progress-fill {
  height: 100%;
  border-radius: inherit;
  background: linear-gradient(90deg, #4f6ef7, #14b8a6);
  transition: width 0.12s linear;
}

.progress-label {
  font-size: 0.8rem;
  color: #62708a;
}

.summary-line {
  font-size: 0.85rem;
  overflow-wrap: anywhere;
}

.ok {
  color: #087e5d;
}

.error {
  margin: 12px 0 0;
  color: #b42318;
  font-size: 0.88rem;
  overflow-wrap: anywhere;
}

.muted {
  color: #62708a;
  font-size: 0.88rem;
}

.hint {
  margin: 12px 0 0;
  font-size: 0.78rem;
  line-height: 1.45;
}

.warn-banner {
  margin: 12px 0 0;
  padding: 10px 12px;
  border: 1px solid rgba(217, 119, 6, 0.45);
  border-radius: 9px;
  background: rgba(245, 158, 11, 0.12);
  color: #92400e;
  font-size: 0.84rem;
  line-height: 1.5;
}

.warn-banner button {
  margin-left: 8px;
}

.zero-box {
  margin-top: 8px;
  padding: 12px 14px;
  border: 1px solid rgba(180, 35, 24, 0.35);
  border-radius: 10px;
  background: rgba(239, 68, 68, 0.06);
}

.zero-box h4 {
  margin: 0 0 6px;
  color: #b42318;
}

.zero-list {
  margin: 6px 0 0;
  padding-left: 18px;
  display: grid;
  gap: 5px;
  font-size: 0.82rem;
  color: #52607a;
}

.hint code {
  font-family: "JetBrains Mono", "SFMono-Regular", Consolas, monospace;
  font-size: 0.9em;
  padding: 0.05em 0.3em;
  border-radius: 4px;
  background: rgba(79, 110, 247, 0.1);
}

.table-wrap {
  max-height: 420px;
  overflow: auto;
  border: 1px solid rgba(148, 163, 184, 0.3);
  border-radius: 10px;
}

table {
  width: 100%;
  border-collapse: collapse;
  font-size: 0.85rem;
}

th,
td {
  padding: 7px 10px;
  text-align: left;
  border-bottom: 1px solid rgba(148, 163, 184, 0.2);
}

th {
  position: sticky;
  top: 0;
  background: rgba(255, 255, 255, 0.92);
  font-size: 0.72rem;
  text-transform: uppercase;
  letter-spacing: 0.08em;
  color: #75839c;
}

tbody tr:last-child td {
  border-bottom: none;
}

.mono {
  font-family: "JetBrains Mono", "SFMono-Regular", Consolas, monospace;
  font-size: 0.8rem;
}

.empty {
  margin: 8px 0 0;
}

@media (max-width: 760px) {
  .scanner-grid {
    grid-template-columns: 1fr;
  }
}

@media (prefers-color-scheme: dark) {
  .eyebrow {
    color: #9db0ff;
  }

  .lede,
  .muted,
  .progress-label,
  .field,
  th {
    color: #9aa8c2;
  }

  .card {
    background: rgba(20, 27, 45, 0.72);
    border-color: rgba(122, 140, 175, 0.25);
    box-shadow: 0 14px 44px rgba(0, 0, 0, 0.28);
  }

  input,
  select,
  th {
    background: rgba(12, 17, 29, 0.7);
    border-color: rgba(122, 140, 175, 0.35);
  }

  th {
    background: rgba(16, 23, 39, 0.95);
  }

  .ghost {
    border-color: rgba(122, 140, 175, 0.4);
  }

  .ghost.danger {
    color: #fca5a5;
    border-color: rgba(252, 165, 165, 0.4);
  }

  .ok {
    color: #6ee7b7;
  }

  .error {
    color: #fca5a5;
  }

  .table-wrap {
    border-color: rgba(122, 140, 175, 0.3);
  }

  .snapshot-list li {
    border-color: rgba(122, 140, 175, 0.28);
  }

  th,
  td {
    border-color: rgba(122, 140, 175, 0.22);
  }
}
</style>
