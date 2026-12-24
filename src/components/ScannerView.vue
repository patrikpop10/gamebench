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
  type WatchResponse,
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
const lockBusyAddress = ref<string | null>(null);
const advancedOpen = ref(false);
const advancedRefineOpen = ref(false);
const guidedNewValue = ref("");
const hitFilter = ref("");
const changedOnly = ref(false);
const smartGroupPinned = ref(false);
const quickStartOpen = ref(readQuickStartOpen());

function readQuickStartOpen(): boolean {
  try {
    return localStorage.getItem("gamebench.quickStartDismissed") !== "1";
  } catch {
    return true;
  }
}

function dismissQuickStart(): void {
  quickStartOpen.value = false;
  try {
    localStorage.setItem("gamebench.quickStartDismissed", "1");
  } catch {
    // localStorage may be unavailable in locked-down webviews; dismissal still works for this session.
  }
}

const changedRowCount = computed(
  () => Object.values(changedAddresses.value).filter(Boolean).length,
);

const filteredHits = computed(() => {
  const query = hitFilter.value.trim().toLowerCase();
  return hits.value.filter((hit) => {
    if (changedOnly.value && !changedAddresses.value[hit.address]) return false;
    if (!query) return true;
    return (
      hit.address.toLowerCase().includes(query) ||
      hit.value.toLowerCase().includes(query) ||
      (hit.region ?? "").toLowerCase().includes(query)
    );
  });
});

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
let attachTimer: number | null = null;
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

// Choosing a process attaches automatically, so scanning needs no separate Attach click.
watch(selectedPid, (pid, oldPid) => {
  if (oldPid !== null && pid !== oldPid) {
    clearResults();
    pointerResult.value = null;
    watchNotice.value = "";
    watchError.value = "";
  }
  if (attachTimer !== null) {
    window.clearTimeout(attachTimer);
    attachTimer = null;
  }
  if (pid === null) {
    attached.value = null;
    attachError.value = "";
    return;
  }
  if (attached.value?.pid !== pid) attachError.value = "";
  if (attached.value?.pid === pid) return;
  attachTimer = window.setTimeout(() => {
    attachTimer = null;
    if (
      selectedPid.value === pid &&
      attached.value?.pid !== pid &&
      !scanBusy.value &&
      !smartScanBusy.value &&
      !refineBusy.value
    ) {
      void attach(pid);
    }
  }, 150);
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

function addCandidate(
  map: Map<string, SmartCandidate>,
  candidate: SmartCandidate,
): void {
  const key = `${candidate.type}|${candidate.value}`;
  if (!map.has(key)) map.set(key, candidate);
}

function cleanNumberText(raw: string): string {
  return raw.replace(/,/g, "").replace(/_/g, "");
}

function buildSmartCandidates(
  rawInput: string,
  preferredType: ScannerValueType,
): SmartCandidate[] {
  const raw = rawInput.trim();
  if (!raw || raw.includes("..")) return [];
  const hasPercent = raw.endsWith("%");
  const numberText = cleanNumberText(hasPercent ? raw.slice(0, -1).trim() : raw);
  if (!/^-?(?:\d+\.?\d*|\.\d+)$/.test(numberText)) return [];
  const parsed = Number(numberText);
  if (!Number.isFinite(parsed)) return [];

  const candidates = new Map<string, SmartCandidate>();
  const add = (candidate: SmartCandidate): void => addCandidate(candidates, candidate);

  if (!hasPercent) {
    if (Number.isInteger(parsed) && parsed >= 0 && parsed <= 4294967295) {
      add({
        label: `Whole number ${parsed} (U32)`,
        type: "U32",
        value: String(parsed),
        title: "Most game counters, health and ammo are stored as a 32-bit whole number",
      });
    } else if (Number.isInteger(parsed) && parsed < 0 && parsed >= -2147483648) {
      add({
        label: `Signed whole number ${parsed} (I32)`,
        type: "I32",
        value: String(parsed),
        title: "Signed 32-bit whole number (for negative values)",
      });
    }
    add({
      label: `32-bit decimal ${parsed} (F32)`,
      type: "F32",
      value: String(parsed),
      title: "Many engines store values such as health or timers as a 32-bit decimal",
    });
    add({
      label: `64-bit decimal ${parsed} (F64)`,
      type: "F64",
      value: String(parsed),
      title: "Some engines store values as a 64-bit decimal (double)",
    });
  }

  let pct: number | null = null;
  if (hasPercent) {
    if (parsed >= 0 && parsed <= 1000) pct = parsed;
  } else if (parsed >= 0.5 && parsed <= 1000) {
    pct =
      (preferredType === "F32" || preferredType === "F64") && parsed <= 1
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
        label: `Percent ${whole} (0–100 whole number)`,
        type: "U32",
        value: String(whole),
        title: "Percentage stored as an integer from 0 to 100",
      });
    }
    add({
      label: `Percent fraction ${fractionRange} (32-bit decimal)`,
      type: "F32",
      value: fractionRange,
      title: "Percentage stored as a 32-bit decimal from 0 to 1; range covers display rounding",
    });
    add({
      label: `Percent fraction ${fractionRange} (64-bit decimal)`,
      type: "F64",
      value: fractionRange,
      title: "Percentage stored as a 64-bit decimal from 0 to 1; range covers display rounding",
    });
    if (isWhole) {
      add({
        label: `Percent ×100 = ${whole * 100}`,
        type: "U32",
        value: String(whole * 100),
        title: "Percentage stored as a scaled integer from 0 to 10000 (37% -> 3700)",
      });
    }
  }

  return Array.from(candidates.values());
}

function isNumericRangeInput(raw: string): boolean {
  const clean = cleanNumberText(raw.trim());
  return /^-?(?:\d+\.?\d*|\.\d+)\.\.-?(?:\d+\.?\d*|\.\d+)$/.test(clean);
}

function buildRangeCandidates(raw: string): SmartCandidate[] {
  const clean = cleanNumberText(raw.trim());
  const hasDecimal = clean.includes(".");
  const hasNegative = clean.startsWith("-") || clean.includes("..-");
  const candidates = new Map<string, SmartCandidate>();
  const add = (candidate: SmartCandidate): void => addCandidate(candidates, candidate);
  if (!hasDecimal) {
    if (hasNegative) {
      add({
        label: `Signed whole number range ${clean} (I32)`,
        type: "I32",
        value: clean,
        title: "Inclusive range for a signed 32-bit whole number",
      });
    } else {
      add({
        label: `Whole number range ${clean} (U32)`,
        type: "U32",
        value: clean,
        title: "Inclusive range for a 32-bit whole number",
      });
    }
  }
  add({
    label: `32-bit decimal range ${clean} (F32)`,
    type: "F32",
    value: clean,
    title: "Inclusive range for a 32-bit decimal",
  });
  add({
    label: `64-bit decimal range ${clean} (F64)`,
    type: "F64",
    value: clean,
    title: "Inclusive range for a 64-bit decimal",
  });
  return Array.from(candidates.values());
}

function isBytePatternInput(raw: string): boolean {
  const tokens = raw.trim().split(/\s+/);
  if (tokens.length < 2) return false;
  return tokens.every((token) => /^(?:[0-9a-fA-F]{1,2}|[?*]{1,2})$/.test(token));
}

type AutoPlanKind = "numeric" | "range" | "string" | "pattern";

interface AutoPlan {
  kind: AutoPlanKind;
  candidates: SmartCandidate[];
  scope: ScannerScanScope;
  label: string;
  explanation: string;
}

const autoPlan = computed<AutoPlan | null>(() => {
  const raw = valueText.value.trim();
  if (!raw) return null;

  if (isNumericRangeInput(raw)) {
    const candidates = buildRangeCandidates(raw);
    return {
      kind: "range",
      candidates,
      scope: scanScope.value,
      label: "Number range",
      explanation: `GameBench will check ${candidates.length} numeric types for the inclusive range ${raw}.`,
    };
  }

  const preferredType = NUMERIC_TYPES.includes(valueType.value) ? valueType.value : "U32";
  const numeric = buildSmartCandidates(raw, preferredType);
  if (numeric.length) {
    return {
      kind: "numeric",
      candidates: numeric,
      scope: scanScope.value,
      label: "Number",
      explanation: `The game might store ${raw} as a whole number, decimal or percentage. GameBench will check ${numeric.length} possibilities at once.`,
    };
  }

  if (isBytePatternInput(raw)) {
    return {
      kind: "pattern",
      candidates: [
        {
          label: "Byte pattern (hex)",
          type: "BytePattern",
          value: raw,
          title: "Exact byte sequence with ? wildcards",
        },
      ],
      scope: "AllReadable",
      label: "Byte pattern",
      explanation: "GameBench will search all readable memory for this exact byte pattern.",
    };
  }

  return {
    kind: "string",
    candidates: [
      {
        label: "Text (UTF-8)",
        type: "Utf8String",
        value: raw,
        title: "Most common text encoding",
      },
      {
        label: "Text (UTF-16)",
        type: "Utf16String",
        value: raw,
        title: "Wide text encoding used by some engines",
      },
    ],
    scope: "AllReadable",
    label: "Text",
    explanation: `GameBench will search all readable memory for the text "${raw}" as UTF-8 and UTF-16.`,
  };
});

const canFind = computed(
  () => selectedPid.value !== null && autoPlan.value !== null && !busy.value,
);

function scanCandidate(type: ScannerValueType, value: string): void {
  valueType.value = type;
  valueText.value = value;
  void scan();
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
    if (compare.value === "Exact") {
      return smartGroups.value.some((group) => group.hitCount > 0);
    }
    return smartGroups.value.some(
      (group) =>
        group.hitCount > 0 && NUMERIC_TYPES.includes(group.valueType as ScannerValueType),
    );
  }
  return sessionId.value !== null && hitCount.value > 0;
});

const canRefineGuided = computed(() => {
  if (busy.value) return false;
  if (smartGroups.value.length > 0) {
    return smartGroups.value.some(
      (group) =>
        group.hitCount > 0 && NUMERIC_TYPES.includes(group.valueType as ScannerValueType),
    );
  }
  return sessionId.value !== null && hitCount.value > 0 && isNumericSession.value;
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

async function attach(pidOverride?: number): Promise<void> {
  const pid = pidOverride ?? selectedPid.value;
  if (pid === null) return;
  attachBusy.value = true;
  attachError.value = "";
  try {
    attached.value = await call<ScannerProcessSummary>("scanner.attach", {
      pid,
    });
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
  smartGroupPinned.value = false;
  compare.value = "Changed";
  exactValue.value = "";
  guidedNewValue.value = "";
  hitFilter.value = "";
  changedOnly.value = false;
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
  smartGroupPinned.value = true;
  loadSmartGroupIntoView(index);
}

async function scan(): Promise<void> {
  if (!canScan.value || selectedPid.value === null) return;
  scanBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  hitFilter.value = "";
  changedOnly.value = false;
  guidedNewValue.value = "";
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
    smartGroupPinned.value = false;
    releaseSessionIds(oldIds);
    applyResponse(response);
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    scanBusy.value = false;
  }
}

async function findValue(): Promise<void> {
  const plan = autoPlan.value;
  if (!plan || selectedPid.value === null || busy.value) return;
  await runMultiScan(plan.candidates, plan.scope);
}

async function runMultiScan(
  candidates: SmartCandidate[],
  scope: ScannerScanScope,
): Promise<void> {
  if (!candidates.length || selectedPid.value === null) return;
  smartScanBusy.value = true;
  scanError.value = "";
  refreshNotice.value = "";
  refreshError.value = "";
  changedAddresses.value = {};
  hitFilter.value = "";
  changedOnly.value = false;
  guidedNewValue.value = "";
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
        scope,
        operationId: opId,
      },
    );

    const oldIds = collectSessionIds();
    releaseSessionIds(oldIds);
    smartGroups.value = response.groups.map((group) => ({
      ...group,
      changedAddresses: {},
    }));
    smartGroupPinned.value = false;
    const firstWithHits = smartGroups.value.findIndex((group) => group.hitCount > 0);
    activeSmartIndex.value =
      firstWithHits >= 0 ? firstWithHits : smartGroups.value.length ? 0 : -1;
    if (activeSmartIndex.value >= 0) {
      loadSmartGroupIntoView(activeSmartIndex.value);
    }
    const groupsWithHits = response.groups.filter((group) => group.hitCount > 0).length;
    refreshNotice.value =
      groupsWithHits > 0
        ? `Checked ${response.groups.length} possible storage type${response.groups.length === 1 ? "" : "s"} in ${response.elapsedMs} ms (${groupsWithHits} matched). ` +
          'Now switch to the game, change the value, and press "I changed it — narrow down".'
        : `Checked ${response.groups.length} possible storage type${response.groups.length === 1 ? "" : "s"} in ${response.elapsedMs} ms, but nothing matched. ` +
          "Check that you picked the running game and typed the value shown in the game, or try Advanced scan options -> All readable memory.";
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
          value:
            compare.value === "Exact"
              ? normalizeScanValue(exactValue.value.trim(), group.valueType)
              : undefined,
        });
        setSmartGroupResponse(i, response, {});
        if (response.hitCount > 0) surviving++;
      } catch (error) {
        if (!firstError) firstError = errorMessage(error);
      }
    }

    if (smartGroups.value.length > 0) {
      const current = smartGroups.value[activeSmartIndex.value];
      if (!current || current.hitCount === 0 || !smartGroupPinned.value) {
        let bestIndex = -1;
        let bestCount = Number.POSITIVE_INFINITY;
        smartGroups.value.forEach((group, index) => {
          if (group.hitCount > 0 && group.hitCount < bestCount) {
            bestCount = group.hitCount;
            bestIndex = index;
          }
        });
        if (bestIndex >= 0 && (!smartGroupPinned.value || !current || current.hitCount === 0)) {
          activeSmartIndex.value = bestIndex;
        } else if (!current || current.hitCount === 0) {
          activeSmartIndex.value = Math.max(
            0,
            Math.min(activeSmartIndex.value, smartGroups.value.length - 1),
          );
        }
      }
      loadSmartGroupIntoView(activeSmartIndex.value);
    }
    const focused = activeSmartGroup.value;
    refreshNotice.value =
      surviving === 0
        ? `No matching locations remain after "${compare.value}". Click Undo refine to step back, or change the value in the game and scan again.`
        : surviving === 1
          ? `Narrowed to one storage type: ${focused?.label ?? "candidate"} with ${focused?.hitCount ?? 0} possible address${focused?.hitCount === 1 ? "" : "es"}.`
          : `Narrowed to ${surviving} candidate types (${focused?.label ?? ""} has ${focused?.hitCount ?? 0}). Change the value in the game again and press "I changed it — narrow down", or enter the new value.`;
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
            ? `Focused "${focus.label}" — inspect its hits or click Changed / Increased to refine all groups`
            : "")
        : `Refreshed ${updated} candidate group${updated === 1 ? "" : "s"}: no candidate values changed. ` +
          "Confirm you picked the running game process, change the value in the game after the scan, then press Refresh values again (or scan for a rarer value).";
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
    refreshNotice.value = `Undid the last refine in ${undone} candidate group${undone === 1 ? "" : "s"}`;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    undoBusy.value = false;
  }
}

async function refine(
  overrideCompare?: ScannerCompare,
  exactOverride?: string,
): Promise<void> {
  if (overrideCompare) compare.value = overrideCompare;
  if (exactOverride !== undefined) exactValue.value = exactOverride.trim();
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
      value:
        compare.value === "Exact"
          ? normalizeScanValue(exactValue.value.trim(), scanValueType.value)
          : undefined,
      operationId: opId,
    });
    applyResponse(response);
    refreshNotice.value =
      response.hitCount === 0
        ? `No matching locations remain after "${compare.value}". Click Undo refine to step back, or change the value in the game and scan again.`
        : `Narrowed to ${response.hitCount} possible address${response.hitCount === 1 ? "" : "es"}.`;
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    refineBusy.value = false;
  }
}

async function refineNewValue(): Promise<void> {
  const value = guidedNewValue.value.trim();
  if (!value) {
    scanError.value = "Type the new value shown in the game first (for example 53 or 42%)";
    return;
  }
  await refine("Exact", value);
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
      "Changed rows are highlighted. Use the guided step above to narrow down to the moving address.";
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
    refreshNotice.value = `Undid the last refine (${response.hitCount} hit${response.hitCount === 1 ? "" : "s"} restored)`;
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
      notes: `${scanValueType.value} · scanned value ${hit.value}`,
    });
    watchNotice.value = `Added ${hit.address} (${hit.value}) to the Watchlist.`;
  } catch (error) {
    watchError.value = errorMessage(error);
  }
}

/** One-click mini-mod: watch the address and freeze it at its current value. */
async function lockHit(hit: ScannerHit): Promise<void> {
  if (scanPid.value === null) return;
  watchError.value = "";
  watchNotice.value = "";
  lockBusyAddress.value = hit.address;
  try {
    const added = await call<WatchResponse>("watch.add", {
      pid: scanPid.value,
      address: hit.address,
      valueType: scanValueType.value,
      notes: `${scanValueType.value} · locked value ${hit.value}`,
    });
    const watchId = added.watch?.id;
    if (!watchId) throw new Error("Watch item was not created");
    await call<WatchResponse>("watch.freeze", {
      id: watchId,
      enabled: true,
      value: hit.value,
    });
    watchNotice.value =
      `Lock value mod active: ${hit.address} will stay at ${hit.value} while the game runs ` +
      '(like infinite gold or health in Megabonk). Open Watchlist to change or unlock it.';
  } catch (error) {
    watchError.value = errorMessage(error);
  } finally {
    lockBusyAddress.value = null;
  }
}

function pointerFromHit(hit: ScannerHit): void {
  pointerTarget.value = hit.address;
  void runPointerScan();
}

async function runPointerScan(): Promise<void> {
  if (scanPid.value === null) {
    pointerError.value = "Scan a process first, then pick a target address";
    return;
  }
  if (!pointerTarget.value.trim()) {
    pointerError.value = "Enter a target address";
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
    snapshotNotice.value = `Saved '${response.snapshot.label}' (${response.snapshot.entryCount} entries)`;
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
    diffError.value = "Pick two snapshots to compare";
    return;
  }
  if (snapshotA.value === snapshotB.value) {
    diffError.value = "Pick two different snapshots";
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

watch(
  () => nav.activeView,
  (view) => {
    if (view === "scanner") void loadProcesses(true);
  },
);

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
  if (attachTimer !== null) {
    window.clearTimeout(attachTimer);
    attachTimer = null;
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
      <h2>Make a simple value mod</h2>
      <p class="lede">
        Works for almost any game — for example, use it in <strong>Megabonk</strong>
        to lock gold, health, ammo or a timer. Pick the running game, type a value
        you can see in the game, change it in-game to narrow down the address,
        then press <strong>Lock value</strong> to keep it fixed or open the
        Watchlist to set a new amount.
      </p>
    </header>

    <article v-if="quickStartOpen" class="card quickstart-card">
      <div class="card-head">
        <h3>Quick start</h3>
        <button class="ghost small" @click="dismissQuickStart">Dismiss</button>
      </div>
      <ol class="quickstart-steps">
        <li>
          <strong>Pick your game</strong> in step 1. GameBench attaches
          automatically (if memory access is blocked, the error includes the
          exact fix).
        </li>
        <li>
          <strong>Type a value you see in the game</strong> — for example, in
          Megabonk note your current gold or health and type <code>245</code> or
          <code>87</code>, then press <strong>Find value</strong>.
        </li>
        <li>
          <strong>Change the value in the game</strong> (spend gold, take damage,
          pause the timer), come back and press
          <strong>I changed it — narrow down</strong>. Repeat until only a few
          addresses remain; if you know the new value, type it instead.
        </li>
        <li>
          <strong>Press Lock value on the right address</strong> to keep it
          fixed while the game runs (one-click “infinite” gold/health), or press
          <strong>Watch</strong> to later type a new amount in the Watchlist.
        </li>
      </ol>
    </article>

    <div class="scanner-grid">
      <article class="card">
        <div class="card-head">
          <h3>1. Choose your game</h3>
          <button class="ghost" :disabled="busy" @click="loadProcesses()">
            Refresh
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
        <select id="process-select" v-model="selectedPid" size="8" :disabled="busy">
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

        <div class="actions">
          <button
            class="ghost small"
            :disabled="selectedPid === null || busy"
            @click="attach()"
          >
            {{ attachBusy ? "Checking…" : "Re-check access" }}
          </button>
          <span v-if="attached" class="ok summary-line">
            ✓ Memory access OK · {{ attachedProcess?.displayName || attached.name }}<template
              v-if="attachedProcess && attachedProcess.displayName && attachedProcess.displayName !== attached.name"
            > ({{ attached.name }})</template>
            · {{ attached.readableRegions }} readable regions
            · {{ formatBytes(attached.readableBytes) }}
          </span>
          <span v-else-if="attachBusy" class="muted summary-line">
            Checking memory access…
          </span>
        </div>
        <p v-if="attached && attached.canReadMemory === false" class="error">
          Memory reads appear blocked for this process; scans may fail until
          permissions are fixed (see hint below).
        </p>
        <p v-if="attachError" class="error">{{ attachError }}</p>
        <p class="muted hint">
          Game running but not listed? Press Refresh (the list also updates
          every 5 seconds). Likely games sort first; Steam/Proton helper
          processes are hidden unless you tick <strong>Show launcher helpers</strong>.
          If Linux blocks memory access, run
          <code>sudo sysctl kernel.yama.ptrace_scope=0</code> or grant
          <code>CAP_SYS_PTRACE</code>.
        </p>
      </article>

      <article class="card">
        <div class="card-head">
          <h3>2. Find a value</h3>
          <button
            v-if="sessionId"
            class="ghost"
            :disabled="busy"
            @click="clearResults"
          >
            Clear results
          </button>
        </div>

        <label class="field" for="value-text">What value do you see in the game?</label>
        <input
          id="value-text"
          v-model="valueText"
          class="find-input"
          type="text"
          placeholder="Try 100, 37%, PlayerName, 48 8B ? 05 or a range like 36..38"
          :disabled="busy"
          spellcheck="false"
          @keyup.enter="findValue()"
        />

        <div v-if="autoPlan" class="detected-plan">
          <p class="detected-plan-summary">
            <span class="chip chip-ok">{{ autoPlan.label }}</span>
            <span class="muted">{{ autoPlan.explanation }}</span>
          </p>
          <div class="plan-chips">
            <span
              v-for="candidate in autoPlan.candidates"
              :key="`${candidate.type}|${candidate.value}`"
              class="plan-chip mono"
              :title="candidate.title"
            >
              {{ candidate.label }}
            </span>
          </div>
        </div>
        <p v-else class="muted hint">
          Type a number (100, 37%, range 36..38), text (PlayerName) or hex bytes
          with wildcards (48 8B ? 05). GameBench detects the format and memory
          scope automatically.
        </p>

        <div class="actions">
          <button
            class="primary"
            :disabled="!canFind"
            :title="autoPlan ? autoPlan.explanation : 'Type a value to find first'"
            @click="findValue()"
          >
            {{ smartScanBusy ? "Searching…" : "Find value" }}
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
              :style="{ transform: `scaleX(${progressPercent / 100})` }"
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

        <button
          class="ghost small advanced-toggle"
          type="button"
          @click="advancedOpen = !advancedOpen"
        >
          {{ advancedOpen ? "Hide advanced scan options" : "Advanced scan options (value type, memory scope, max hits)" }}
        </button>

        <div v-show="advancedOpen" class="advanced-scan">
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
            <div class="refine-action">
              <button
                class="ghost"
                :disabled="!canScan"
                @click="scan"
              >
                {{ scanBusy ? "Scanning…" : `Scan as ${valueType} only` }}
              </button>
            </div>
          </div>
          <div v-if="percentSuggestions.length" class="percent-helper">
            <span class="muted quick-label">
              If {{ valueText.trim() }} means that percentage, scan one type:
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
            <strong>Writable only</strong> skips code and read-only data, which
            removes most false hits for values that change in-game. Use
            <strong>All readable memory</strong> for strings and byte patterns.
            Numeric values accept a plain number, percentages (<code>37%</code>)
            or an inclusive range (<code>36.5..37.5</code>). <strong>Max hits</strong>
            defaults to 50,000; raise it to 100,000 if a scan reports truncation.
            The typed scan button searches only the selected type/scope.
          </p>
        </div>

        <div v-if="sessionId" class="refine-box guided-refine">
          <div class="refine-head">
            <h4>3. Change it in the game, then narrow down</h4>
            <div class="toolbar">
              <button
                class="ghost small"
                :disabled="!canRefresh"
                title="Re-read every candidate address without discarding any; changed rows are highlighted"
                @click="refreshValues"
              >
                {{ refreshBusy ? "Checking…" : "Check live values" }}
              </button>
              <button
                class="ghost small"
                :disabled="!canUndoRefine"
                @click="undoRefine"
              >
                {{ undoBusy
                  ? "Undoing…"
                  : smartGroups.length
                    ? "Undo refine (all types)"
                    : `Undo refine${historyDepth ? ` (${historyDepth})` : ""}` }}
              </button>
            </div>
          </div>
          <p class="muted hint refine-tip">
            Switch to the game and change the value you are tracking (spend gold,
            take damage, pause a timer…). Then press
            <strong>I changed it — narrow down</strong>. Repeat until only one
            address remains. If you know the new number shown in the game, type it
            on the right instead.
          </p>
          <div class="guided-actions">
            <button
              class="primary guided-main"
              :disabled="!canRefineGuided || refineBusy"
              :title="canRefineGuided
                ? 'Compare current memory with the scanned value and keep only addresses that changed'
                : 'Changed comparison needs a number scan; use the new-value box for text or byte patterns'"
              @click="refine('Changed')"
            >
              {{ refineBusy ? "Narrowing…" : "I changed it — narrow down" }}
            </button>
            <div class="new-value-row">
              <input
                id="guided-new-value"
                v-model="guidedNewValue"
                type="text"
                placeholder="New value shown in the game (e.g. 53)"
                :disabled="busy"
                spellcheck="false"
                @keyup.enter="refineNewValue()"
              />
              <button
                class="ghost"
                :disabled="busy || !guidedNewValue.trim()"
                @click="refineNewValue()"
              >
                Use new value
              </button>
            </div>
          </div>

          <button
            class="ghost small advanced-toggle"
            type="button"
            @click="advancedRefineOpen = !advancedRefineOpen"
          >
            {{ advancedRefineOpen ? "Hide advanced refine options" : "Advanced refine options (Unchanged, Increased, Decreased, Exact…)" }}
          </button>
          <div v-show="advancedRefineOpen" class="advanced-refine">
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
              Possible storage types ({{ smartGroups.length }})
              <template v-if="activeSmartGroup">
                · showing: <span class="mono">{{ activeSmartGroup.label }}</span>
              </template>
            </strong>
            <span class="muted">
              Click a type card to inspect its addresses. Narrowing, checking live
              values and undoing apply to every type at once.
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
          <code>[likely game]</code> process in step 1 and press Find value again.
        </p>

        <p v-if="truncated || initialTruncated" class="warn-banner">
          <strong>
            {{ initialTruncated ? "Initial scan" : "Last refine" }} was capped at
            {{ scanMaxResults.toLocaleString() }} hits.
          </strong>
          Addresses past the cap were dropped, so the real address may be
          missing. Undo the refine, raise <strong>Max hits</strong> to 100,000
          (or scan for a rarer value), then scan again.
          <button
            class="small ghost"
            :disabled="busy"
            @click="maxResults = 100000; advancedOpen = true"
          >
            Set Max hits to 100,000
          </button>
        </p>

        <p v-if="refreshNotice" class="ok notice">{{ refreshNotice }}</p>
        <p v-if="refreshError" class="error">{{ refreshError }}</p>
        <p v-if="sessionId && hits.length && !isNumericSession" class="muted hint">
          "I changed it" comparison needs a numeric scan. For text or byte
          patterns, use the new-value box or Exact refine to narrow down.
        </p>

        <div v-if="hits.length" class="result-filter">
          <input
            v-model="hitFilter"
            type="text"
            placeholder="Filter loaded hits by address, value or memory region"
            spellcheck="false"
          />
          <label class="toggle-row filter-toggle">
            <input v-model="changedOnly" type="checkbox" :disabled="changedRowCount === 0" />
            <span>Changed only ({{ changedRowCount }})</span>
          </label>
          <span v-if="hitFilter.trim() || changedOnly" class="muted">
            showing {{ filteredHits.length }} of {{ hits.length }} loaded
          </span>
          <button
            v-if="hitFilter.trim() || changedOnly"
            class="ghost small"
            @click="hitFilter = ''; changedOnly = false"
          >
            Clear filter
          </button>
        </div>

        <div v-if="filteredHits.length" class="table-wrap">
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
                v-for="(hit, index) in filteredHits"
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
                    v-if="isNumericSession"
                    class="small primary"
                    :disabled="busy || scanPid === null || lockBusyAddress === hit.address"
                    title="One-click value mod: watch this address and keep rewriting it at this value while the game runs"
                    @click="lockHit(hit)"
                  >
                    {{ lockBusyAddress === hit.address ? "Locking…" : "Lock value" }}
                  </button>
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
        <p v-else-if="hits.length" class="muted empty">
          No loaded hits match this filter. Clear the filter or Load more.
        </p>
        <div v-else-if="sessionId" class="zero-box">
          <h4>{{ smartAllEmpty ? "No storage type matched" : "0 candidates left" }}</h4>
          <p v-if="smartAllEmpty" class="muted">
            None of the checked types/values matched any address. Confirm you
            picked the running game process, then try raising <strong>Max hits</strong>,
            opening <strong>Advanced scan options</strong> and choosing
            <strong>All readable memory</strong>, or searching for a different
            value.
          </p>
          <p v-else class="muted">Narrowing removed every address. The most common causes:</p>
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
              The value was stored in another format — use the new-value box for
              the new value shown in the game, or open
              <strong>Advanced scan options</strong> to try a specific type
              (Integer types, Float types, or a percentage helper).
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
          No results yet. Pick your game in step 1, type a value you see in the
          game, and press <strong>Find value</strong>.
        </p>

        <p v-if="watchNotice" class="ok notice watch-notice">
          {{ watchNotice }}
          <button
            class="small ghost"
            @click="nav.activeView = 'watchlist'"
          >
            Open Watchlist
          </button>
        </p>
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
          Save the current numeric scan to a local checksummed <code>.gbs</code>
          file, then diff two snapshots to see which addresses changed between
          two points in the game.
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
  max-width: 720px;
  margin: 0;
  color: var(--text-2);
  font-size: 14px;
}

.scanner-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 20px;
}

.results-card,
.wide-card {
  grid-column: 1 / -1;
}

.card {
  padding: 20px;
  border: 1px solid var(--border);
  border-radius: var(--radius-card);
  background: var(--surface);
}

.card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 16px;
}

h3 {
  margin: 0;
  font-size: 16px;
  font-weight: 500;
}

h4 {
  margin: 0 0 8px;
  font-size: 14px;
  font-weight: 500;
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

.field {
  display: block;
  margin: 0 0 4px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-2);
}

.select-field {
  margin-top: 16px;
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

.selected-process {
  margin: 8px 0 0;
  font-size: 13px;
  overflow-wrap: anywhere;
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

select[size] {
  padding: 4px;
  min-height: 160px;
}

select[size] option {
  padding: 4px 8px;
  border-radius: 4px;
}

input:not([type="checkbox"]):focus,
select:focus {
  border-color: var(--accent);
}

.actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-top: 16px;
}

.scan-inputs {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: flex-end;
}

.scan-inputs > div {
  min-width: 112px;
  flex: 0 1 auto;
}

.scan-inputs .grow {
  flex: 1 1 180px;
}

.scan-inputs .max-results {
  flex: 0 1 100px;
}

.refine-box {
  margin-top: 20px;
  padding-top: 16px;
  border-top: 1px solid var(--border);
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
  margin: 12px 0 4px;
}

.percent-helper {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-top: 12px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.smart-groups {
  margin-top: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.smart-groups-head {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  justify-content: space-between;
  gap: 8px;
  font-size: 13px;
}

.smart-group-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  gap: 8px;
  margin-top: 12px;
}

.smart-group-card {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 4px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface);
  color: var(--text);
  text-align: left;
  font-weight: 400;
  transition:
    background-color 140ms var(--ease),
    border-color 140ms var(--ease);
}

.smart-group-card:hover:not(:disabled) {
  background: var(--surface-3);
}

.smart-group-card.active {
  border-color: var(--accent-border);
  background: var(--accent-soft);
}

.smart-group-card.empty {
  opacity: 0.55;
}

.smart-group-label {
  font-family: var(--font-mono);
  font-size: 12px;
  overflow-wrap: anywhere;
}

.smart-group-meta {
  font-size: 12px;
  color: var(--text-2);
}

.group-changed {
  color: var(--ok);
  font-weight: 500;
}

.quick-label,
.quick-note {
  font-size: 12px;
}

.result-head-right {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 12px;
}

.region-cell {
  max-width: 240px;
  overflow-wrap: anywhere;
  font-size: 12px;
}

.refine-action {
  display: flex;
  align-items: flex-end;
}

.progress {
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin-top: 16px;
}

.progress-track {
  height: 8px;
  overflow: hidden;
  border-radius: 4px;
  background: var(--surface-3);
}

.progress-fill {
  width: 100%;
  height: 100%;
  border-radius: 4px;
  background: var(--accent);
  transform-origin: left center;
  transition: transform 120ms linear;
}

.progress-label {
  font-family: var(--font-mono);
  font-size: 12px;
  color: var(--text-2);
  font-variant-numeric: tabular-nums;
}

.summary-line {
  font-size: 13px;
  overflow-wrap: anywhere;
}

.notice {
  margin: 12px 0 0;
  font-size: 13px;
}

.ok {
  color: var(--ok);
}

.error {
  margin: 12px 0 0;
  color: var(--danger);
  font-size: 13px;
  overflow-wrap: anywhere;
}

.hint {
  margin: 12px 0 0;
  font-size: 12px;
  line-height: 1.55;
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

.warn-banner button {
  margin-left: 8px;
}

.zero-box {
  margin-top: 8px;
  padding: 12px 16px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.zero-box h4 {
  margin: 0 0 4px;
  color: var(--text);
}

.zero-list {
  margin: 8px 0 0;
  padding-left: 20px;
  display: grid;
  gap: 4px;
  font-size: 13px;
  color: var(--text-2);
}

.hint code,
.zero-box code {
  font-family: var(--font-mono);
  font-size: 0.92em;
  padding: 1px 4px;
  border-radius: 4px;
  background: var(--surface-3);
  color: var(--text);
}

.table-wrap {
  max-height: 420px;
  overflow: auto;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface);
}

table {
  width: 100%;
  border-collapse: collapse;
  font-size: 13px;
}

th,
td {
  padding: 8px 12px;
  text-align: left;
  border-bottom: 1px solid var(--border);
}

th {
  position: sticky;
  top: 0;
  background: var(--surface-2);
  font-size: 12px;
  font-weight: 500;
  color: var(--text-3);
}

tbody tr:hover td {
  background: var(--surface-2);
}

tbody tr:last-child td {
  border-bottom: none;
}

.table-wrap tbody tr.row-changed td {
  background: var(--ok-soft);
}

.table-wrap tbody tr.row-changed td:first-child {
  box-shadow: inset 2px 0 0 var(--ok);
}

.table-wrap tbody tr.row-changed td:first-child::after {
  content: "";
  display: inline-block;
  width: 6px;
  height: 6px;
  margin-left: 6px;
  border-radius: 2px;
  background: var(--ok);
  vertical-align: 1px;
}

.row-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.mono {
  font-family: var(--font-mono);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}

.empty {
  margin: 12px 0 0;
}

.small-input {
  flex: 0 1 104px;
  min-width: 96px;
}

.pointer-result,
.diff-result {
  margin-top: 16px;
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
  font-size: 13px;
  overflow-wrap: anywhere;
}

.chain-meta {
  font-size: 12px;
  margin-top: 4px;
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
  gap: 8px;
  max-height: 180px;
  overflow: auto;
}

.snapshot-list li {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
  font-size: 13px;
}

.snapshot-list li .muted {
  flex: 1 1 auto;
  overflow-wrap: anywhere;
}

.snapshot-id {
  flex: 0 0 auto;
}

.diff-result .table-wrap {
  margin-top: 12px;
  max-height: 260px;
}

.quickstart-card {
  margin: 0 0 20px;
}

.quickstart-steps {
  display: grid;
  gap: 8px;
  margin: 0;
  padding-left: 20px;
  color: var(--text-2);
  font-size: 13px;
}

.quickstart-steps strong {
  color: var(--text);
}

.find-input {
  padding: 12px 14px;
  font-size: 15px;
}

.detected-plan {
  margin-top: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.detected-plan-summary {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin: 0 0 8px;
  font-size: 13px;
}

.chip {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--surface);
  color: var(--text-2);
  font-size: 11px;
  font-weight: 500;
  white-space: nowrap;
}

.chip-ok {
  color: var(--accent-ink);
  background: var(--accent-soft);
  border-color: var(--accent-border);
}

.plan-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.plan-chip {
  padding: 3px 8px;
  border: 1px solid var(--border);
  border-radius: 6px;
  background: var(--surface);
  color: var(--text-2);
  font-size: 11px;
}

.advanced-toggle {
  margin-top: 14px;
}

.advanced-scan,
.advanced-refine {
  margin-top: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.toolbar {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.refine-box.guided-refine {
  padding: 14px;
  border: 1px solid var(--accent-border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.guided-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-top: 12px;
}

.guided-main {
  padding: 10px 16px;
  font-size: 14px;
}

.new-value-row {
  display: flex;
  flex: 1 1 280px;
  align-items: center;
  gap: 8px;
}

.new-value-row input {
  flex: 1 1 160px;
}

.result-filter {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-top: 14px;
}

.result-filter input[type="text"] {
  flex: 1 1 240px;
  max-width: 420px;
}

.filter-toggle {
  align-items: center;
  margin-top: 0;
}

.watch-notice {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

@media (max-width: 760px) {
  .scanner-grid {
    grid-template-columns: 1fr;
  }
}
</style>
