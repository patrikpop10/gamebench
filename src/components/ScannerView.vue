<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from "vue";
import {
  call,
  onEvent,
  type ScannerCompare,
  type ScannerHit,
  type ScannerPageResponse,
  type ScannerProcess,
  type ScannerProcessSummary,
  type ScannerProgressEvent,
  type ScannerScanResponse,
  type ScannerValueType,
} from "../lib/bridge";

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
const selectedPid = ref<number | null>(null);
const attachBusy = ref(false);
const attachError = ref("");
const attached = ref<ScannerProcessSummary | null>(null);

const valueType = ref<ScannerValueType>("U32");
const valueText = ref("");
const maxResults = ref(2000);
const scanBusy = ref(false);
const refineBusy = ref(false);
const scanError = ref("");
const operationId = ref<string | null>(null);
const progress = ref<ScannerProgressEvent | null>(null);

const sessionId = ref<string | null>(null);
const hits = ref<ScannerHit[]>([]);
const hitCount = ref(0);
const truncated = ref(false);
const elapsedMs = ref<number | null>(null);
const pageBusy = ref(false);
const compare = ref<ScannerCompare>("Changed");
const exactValue = ref("");

let unlistenProgress: (() => void) | null = null;
let refreshTimer: number | null = null;
let opCounter = 0;

function shorten(text: string, max: number): string {
  return text.length <= max ? text : `${text.slice(0, max - 1)}…`;
}

const filteredProcesses = computed(() => {
  const query = processFilter.value.trim().toLowerCase();
  if (!query) return processes.value;
  return processes.value.filter(
    (p) =>
      p.name.toLowerCase().includes(query) ||
      String(p.pid).includes(query) ||
      p.cmdline.toLowerCase().includes(query),
  );
});

const busy = computed(
  () => scanBusy.value || refineBusy.value || attachBusy.value || pageBusy.value,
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
      return "e.g. 123.5";
    case "Utf8String":
      return "e.g. PlayerName";
    case "Utf16String":
      return "e.g. PlayerName";
    case "BytePattern":
      return "hex bytes with wildcards, e.g. DE AD ?? EF";
    default:
      return "integer value, e.g. 100";
  }
});

const canScan = computed(
  () =>
    selectedPid.value !== null &&
    valueText.value.trim().length > 0 &&
    !busy.value,
);

const canRefine = computed(
  () =>
    sessionId.value !== null &&
    hitCount.value > 0 &&
    !busy.value &&
    (compare.value !== "Exact" || exactValue.value.trim().length > 0),
);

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
  const base = `${p.name}  ·  pid ${p.pid}`;
  return p.cmdline ? `${base}  ·  ${shorten(p.cmdline, 90)}` : base;
}

async function loadProcesses(silent = false): Promise<void> {
  if (!silent) attachError.value = "";
  try {
    const response = await call<{ processes: ScannerProcess[] }>(
      "scanner.processes",
    );
    processes.value = response.processes;
    if (
      selectedPid.value === null ||
      !processes.value.some((p) => p.pid === selectedPid.value)
    ) {
      selectedPid.value = processes.value[0]?.pid ?? null;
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

function clearResults(): void {
  const oldSession = sessionId.value;
  sessionId.value = null;
  hits.value = [];
  hitCount.value = 0;
  truncated.value = false;
  elapsedMs.value = null;
  progress.value = null;
  scanError.value = "";
  compare.value = "Changed";
  exactValue.value = "";
  if (oldSession) {
    void call("scanner.release", { sessionId: oldSession }).catch(() => undefined);
  }
}

async function scan(): Promise<void> {
  if (!canScan.value || selectedPid.value === null) return;
  scanBusy.value = true;
  scanError.value = "";
  progress.value = null;
  const opId = newOperationId();
  operationId.value = opId;

  try {
    const response = await call<ScannerScanResponse>("scanner.scan", {
      pid: selectedPid.value,
      valueType: valueType.value,
      value: valueText.value.trim(),
      maxResults: Math.max(1, Math.min(100000, Math.round(maxResults.value))),
      operationId: opId,
    });
    applyResponse(response);
  } catch (error) {
    scanError.value = errorMessage(error);
  } finally {
    if (operationId.value === opId) operationId.value = null;
    scanBusy.value = false;
  }
}

async function refine(): Promise<void> {
  if (!canRefine.value || !sessionId.value) return;
  refineBusy.value = true;
  scanError.value = "";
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

function applyResponse(response: ScannerScanResponse): void {
  const previousSession = sessionId.value;
  if (previousSession && previousSession !== response.sessionId) {
    void call("scanner.release", { sessionId: previousSession }).catch(
      () => undefined,
    );
  }
  sessionId.value = response.sessionId;
  hits.value = response.hits;
  hitCount.value = response.hitCount;
  truncated.value = response.truncated;
  elapsedMs.value = response.elapsedMs;
  if (compare.value === "Exact" && !exactValue.value) {
    exactValue.value = response.value;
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

  await loadProcesses();
  refreshTimer = window.setInterval(() => {
    if (!busy.value && document.visibilityState === "visible") {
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
  if (sessionId.value) {
    void call("scanner.release", { sessionId: sessionId.value }).catch(
      () => undefined,
    );
  }
});
</script>

<template>
  <section class="scanner">
    <header class="view-intro">
      <p class="eyebrow">M1 · memory scanner core</p>
      <h2>Process memory scanner</h2>
      <p class="lede">
        Attach to a local Linux process, scan readable memory for typed values,
        strings or byte patterns, then refine hits. Scans run in the C# backend
        on Anvil buffers/SIMD; progress streams back as Tauri events.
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
          placeholder="name or pid"
          spellcheck="false"
        />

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

        <p class="muted hint">
          Game running but missing? Press Refresh (the list auto-refreshes every
          5s); filtering also matches command-line paths (Proton/Wine/Flatpak).
          If scans report permission denied on Linux, run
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
            {{ attached.name }} · {{ attached.readableRegions }} readable regions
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
          <div class="grow">
            <label class="field" for="value-text">Value</label>
            <input
              id="value-text"
              v-model="valueText"
              type="text"
              :placeholder="valuePlaceholder"
              :disabled="busy"
              spellcheck="false"
              @keyup.enter="scan"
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

        <div class="actions">
          <button class="primary" :disabled="!canScan" @click="scan">
            {{ scanBusy ? "Scanning…" : "Scan memory" }}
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
            {{ truncated ? "truncated · " : "" }}{{ elapsedMs }} ms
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
            {{ progress.kind }} · {{ progressPercent }}% ·
            {{ progress.hitCount }} hits ·
            {{ formatBytes(progress.workDone) }} /
            {{ formatBytes(progress.workTotal) }}
          </span>
        </div>

        <p v-if="scanError" class="error">{{ scanError }}</p>

        <div v-if="sessionId" class="refine-box">
          <h4>3 · Refine</h4>
          <div class="scan-inputs">
            <div>
              <label class="field" for="compare-mode">Compare</label>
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
                @keyup.enter="refine"
              />
            </div>
            <div class="refine-action">
              <button
                class="primary"
                :disabled="!canRefine"
                @click="refine"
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
          <span v-if="sessionId" class="muted">
            showing {{ hits.length }} of {{ hitCount }}
          </span>
        </div>

        <div v-if="hits.length" class="table-wrap">
          <table>
            <thead>
              <tr>
                <th>#</th>
                <th>Address</th>
                <th>Value</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="(hit, index) in hits" :key="`${hit.address}-${index}`">
                <td class="muted">{{ index + 1 }}</td>
                <td class="mono">{{ hit.address }}</td>
                <td class="mono">{{ hit.value }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p v-else class="muted empty">
          No results yet. Attach to a process and run a scan.
        </p>

        <div v-if="sessionId && hits.length < hitCount" class="actions">
          <button class="ghost" :disabled="pageBusy" @click="loadMore">
            {{ pageBusy ? "Loading…" : `Load more (${hitCount - hits.length} left)` }}
          </button>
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

  th,
  td {
    border-color: rgba(122, 140, 175, 0.22);
  }
}
</style>
