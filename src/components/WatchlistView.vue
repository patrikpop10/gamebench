<script setup lang="ts">
import { onBeforeUnmount, onMounted, reactive, ref } from "vue";
import {
  call,
  type TablesListResponse,
  type WatchItem,
  type WatchResponse,
} from "../lib/bridge";
import { nav, openDecompilerMethod } from "../lib/navigation";

const watches = ref<WatchItem[]>([]);
const undoCount = ref(0);
const editValues = reactive<Record<string, string>>({});
const loadError = ref("");
const actionError = ref("");
const notice = ref("");
const busy = ref(false);

const tableName = ref("");
const tables = ref<string[]>([]);
const loadPid = ref("");
const tableError = ref("");
const tableNotice = ref("");

let refreshTimer: number | null = null;

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function ensureEditValues(): void {
  for (const watch of watches.value) {
    if (!(watch.id in editValues)) editValues[watch.id] = watch.value;
  }
}

function applyResponse(response: WatchResponse): void {
  watches.value = response.watches ?? [];
  undoCount.value = response.undoCount ?? 0;
  ensureEditValues();
  if (response.watch) editValues[response.watch.id] = response.watch.value;
  if (response.tables) tables.value = response.tables;
}

async function loadWatches(silent = false): Promise<void> {
  if (!silent) loadError.value = "";
  try {
    const response = await call<WatchResponse>("watch.list");
    applyResponse(response);
  } catch (error) {
    if (!silent) loadError.value = errorMessage(error);
  }
}

async function loadTables(): Promise<void> {
  tableError.value = "";
  try {
    const response = await call<TablesListResponse>("tables.list");
    tables.value = response.tables;
  } catch (error) {
    tableError.value = errorMessage(error);
  }
}

async function runAction(action: () => Promise<void>): Promise<void> {
  busy.value = true;
  actionError.value = "";
  notice.value = "";
  try {
    await action();
  } catch (error) {
    actionError.value = errorMessage(error);
  } finally {
    busy.value = false;
  }
}

async function setValue(watch: WatchItem): Promise<void> {
  await runAction(async () => {
    const value = (editValues[watch.id] ?? watch.value).trim();
    if (!value) throw new Error("Enter a value to write");
    const response = await call<WatchResponse>("watch.setValue", {
      id: watch.id,
      value,
    });
    applyResponse(response);
    notice.value = `Set ${watch.address} = ${response.watch?.value ?? value}`;
  });
}

async function toggleFreeze(watch: WatchItem, event: Event): Promise<void> {
  const enabled = (event.target as HTMLInputElement).checked;
  await runAction(async () => {
    const response = await call<WatchResponse>("watch.freeze", {
      id: watch.id,
      enabled,
    });
    applyResponse(response);
    notice.value = enabled
      ? `Freezing ${watch.address} at ${response.watch?.frozenValue ?? response.watch?.value}`
      : `Unfroze ${watch.address}`;
  });
}

async function undoLast(): Promise<void> {
  await runAction(async () => {
    const response = await call<WatchResponse>("watch.undo", {});
    if (!response.undone) {
      notice.value = "Nothing to undo";
      return;
    }
    applyResponse(response);
    notice.value = `Undid edit: restored ${response.address} to ${response.restoredValue}`;
  });
}

async function removeWatch(watch: WatchItem): Promise<void> {
  await runAction(async () => {
    const response = await call<WatchResponse>("watch.remove", {
      id: watch.id,
    });
    applyResponse(response);
    delete editValues[watch.id];
    notice.value = `Removed ${watch.address}`;
  });
}

function openLinkedMethod(watch: WatchItem): void {
  const link = watch.linkedMethod;
  if (!link?.assemblyPath) {
    notice.value = "This method link has no assembly path; link it again from the Decompiler tab";
    return;
  }
  openDecompilerMethod(link.assemblyPath, link.methodToken);
}

async function unlinkMethod(watch: WatchItem): Promise<void> {
  await runAction(async () => {
    const response = await call<WatchResponse>("watch.unlinkMethod", {
      id: watch.id,
    });
    applyResponse(response);
    notice.value = `Unlinked method from ${watch.address}`;
  });
}

async function clearWatches(): Promise<void> {
  await runAction(async () => {
    const response = await call<WatchResponse>("watch.clear");
    applyResponse(response);
    for (const key of Object.keys(editValues)) delete editValues[key];
    notice.value = "Watchlist cleared";
  });
}

async function saveTable(): Promise<void> {
  tableError.value = "";
  tableNotice.value = "";
  const name = tableName.value.trim();
  if (!name) {
    tableError.value = "Enter a table name first";
    return;
  }
  busy.value = true;
  try {
    const response = await call<WatchResponse>("tables.save", { name });
    if (response.tables) tables.value = response.tables;
    tableNotice.value = `Saved table '${response.name}' (${watches.value.length} entries)`;
  } catch (error) {
    tableError.value = errorMessage(error);
  } finally {
    busy.value = false;
  }
}

async function loadTable(name: string): Promise<void> {
  tableError.value = "";
  tableNotice.value = "";
  busy.value = true;
  try {
    const parameters: Record<string, unknown> = { name };
    const pidText = loadPid.value.trim();
    if (pidText) {
      const pid = Number(pidText);
      if (!Number.isInteger(pid) || pid <= 0) {
        throw new Error("Process id override must be a positive integer.");
      }
      parameters.pid = pid;
    }
    const response = await call<WatchResponse>("tables.load", parameters);
    applyResponse(response);
    tableNotice.value = `Loaded table '${response.name}'`;
    actionError.value = "";
  } catch (error) {
    tableError.value = errorMessage(error);
  } finally {
    busy.value = false;
  }
}

async function deleteTable(name: string): Promise<void> {
  tableError.value = "";
  tableNotice.value = "";
  busy.value = true;
  try {
    const response = await call<WatchResponse>("tables.delete", { name });
    if (response.tables) tables.value = response.tables;
    tableNotice.value = response.deleted ? `Deleted table '${name}'` : "Table was already gone";
  } catch (error) {
    tableError.value = errorMessage(error);
  } finally {
    busy.value = false;
  }
}

onMounted(async () => {
  await Promise.all([loadWatches(), loadTables()]);
  refreshTimer = window.setInterval(() => {
    if (
      nav.activeView === "watchlist" &&
      !busy.value &&
      document.visibilityState === "visible"
    ) {
      void loadWatches(true);
    }
  }, 1000);
});

onBeforeUnmount(() => {
  if (refreshTimer !== null) {
    window.clearInterval(refreshTimer);
    refreshTimer = null;
  }
});
</script>

<template>
  <section class="watchlist">
    <header class="view-intro">
      <h2>Watchlist</h2>
      <p class="lede">
        Watch addresses found in the scanner, edit values with undo, freeze them
        at a fixed value, and save address tables locally. Link a watch to a
        decompiled method to jump back to its code.
      </p>
    </header>

    <div class="watch-grid">
      <article class="card">
        <div class="card-head">
          <h3>Watched values</h3>
          <div class="toolbar">
            <button class="ghost" :disabled="busy" @click="loadWatches()">
              Refresh
            </button>
            <button
              class="ghost"
              :disabled="busy || undoCount === 0"
              @click="undoLast"
            >
              Undo last edit{{ undoCount ? ` (${undoCount})` : "" }}
            </button>
            <button
              class="ghost danger"
              :disabled="busy || watches.length === 0"
              @click="clearWatches"
            >
              Clear all
            </button>
          </div>
        </div>

        <p class="muted">
          Add addresses from the <strong>Memory scanner</strong> results with
          <code>Watch</code>. Values refresh every second; freezing rewrites the
          value at roughly 20 Hz.
        </p>

        <p v-if="notice" class="ok notice">{{ notice }}</p>
        <p v-if="actionError" class="error">{{ actionError }}</p>
        <p v-if="loadError" class="error">{{ loadError }}</p>

        <div v-if="watches.length" class="table-wrap">
          <table>
            <thead>
              <tr>
                <th>Address</th>
                <th>Type</th>
                <th>Current value</th>
                <th>Edit</th>
                <th>Freeze</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="watch in watches" :key="watch.id">
                <td>
                  <div class="mono">{{ watch.address }}</div>
                  <div v-if="watch.notes" class="muted notes">
                    {{ watch.notes }}
                  </div>
                  <div v-if="watch.linkedMethod" class="linked-method">
                    <div class="mono linked-signature">
                      {{ watch.linkedMethod.signature }}
                    </div>
                    <div class="muted linked-meta">
                      {{ watch.linkedMethod.typeName }} · {{ watch.linkedMethod.methodToken }}
                    </div>
                    <div class="linked-actions">
                      <button
                        class="small ghost"
                        :disabled="busy || !watch.linkedMethod.assemblyPath"
                        :title="watch.linkedMethod.assemblyPath ? 'Open this method in the Decompiler tab' : 'No assembly path recorded'"
                        @click="openLinkedMethod(watch)"
                      >
                        Open in Decompiler
                      </button>
                      <button
                        class="small ghost danger"
                        :disabled="busy"
                        @click="unlinkMethod(watch)"
                      >
                        Unlink
                      </button>
                    </div>
                  </div>
                  <div v-if="watch.error" class="error row-error">
                    {{ watch.error }}
                  </div>
                </td>
                <td class="mono">{{ watch.valueType }}</td>
                <td>
                  <span class="mono">{{ watch.value }}</span>
                  <div v-if="watch.frozen" class="frozen-note">
                    frozen at {{ watch.frozenValue }}
                  </div>
                </td>
                <td>
                  <div class="edit-cell">
                    <input
                      v-model="editValues[watch.id]"
                      :disabled="busy"
                      class="edit-input"
                      spellcheck="false"
                      @keyup.enter="setValue(watch)"
                    />
                    <button
                      class="small primary"
                      :disabled="busy"
                      @click="setValue(watch)"
                    >
                      Set
                    </button>
                  </div>
                </td>
                <td>
                  <label class="freeze-toggle">
                    <input
                      type="checkbox"
                      :checked="watch.frozen"
                      :disabled="busy"
                      @change="toggleFreeze(watch, $event)"
                    />
                    <span>{{ watch.frozen ? "Frozen" : "Freeze" }}</span>
                  </label>
                </td>
                <td>
                  <button
                    class="small ghost danger"
                    :disabled="busy"
                    @click="removeWatch(watch)"
                  >
                    Remove
                  </button>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
        <p v-else class="muted empty">
          Watchlist is empty. Scan for a value, then click <code>Watch</code> on
          a result row.
        </p>
      </article>

      <article class="card">
        <h3>Saved tables</h3>
        <p class="muted">
          Tables are JSON files in the local data directory
          (<code>~/.local/share/gamebench/data/tables</code>, override with
          <code>GAMEBENCH_DATA_DIR</code>).
        </p>

        <div class="save-row">
          <div class="grow">
            <label class="field" for="table-name">Save current watchlist as</label>
            <input
              id="table-name"
              v-model="tableName"
              type="text"
              placeholder="e.g. Go Next health"
              :disabled="busy || watches.length === 0"
              spellcheck="false"
              @keyup.enter="saveTable"
            />
          </div>
          <button
            class="primary"
            :disabled="busy || watches.length === 0 || !tableName.trim()"
            @click="saveTable"
          >
            Save table
          </button>
        </div>

        <div class="load-row">
          <label class="field" for="load-pid">Process id override (optional)</label>
          <input
            id="load-pid"
            v-model="loadPid"
            type="text"
            placeholder="default: saved pid"
            :disabled="busy"
            spellcheck="false"
          />
        </div>

        <p v-if="tableNotice" class="ok notice">{{ tableNotice }}</p>
        <p v-if="tableError" class="error">{{ tableError }}</p>

        <ul v-if="tables.length" class="table-list">
          <li v-for="name in tables" :key="name">
            <span class="mono">{{ name }}</span>
            <span class="table-actions">
              <button class="small primary" :disabled="busy" @click="loadTable(name)">
                Load
              </button>
              <button class="small ghost danger" :disabled="busy" @click="deleteTable(name)">
                Delete
              </button>
            </span>
          </li>
        </ul>
        <p v-else class="muted empty">No saved tables yet.</p>
      </article>
    </div>
  </section>
</template>

<style scoped>
.watchlist {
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
  max-width: 680px;
  margin: 0;
  color: var(--text-2);
  font-size: 14px;
}

.watch-grid {
  display: grid;
  gap: 20px;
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
  margin: 0 0 12px;
  font-size: 16px;
  font-weight: 500;
}

.card-head h3 {
  margin: 0;
}

.toolbar {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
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

.linked-method {
  margin-top: 8px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-left: 2px solid var(--accent);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.linked-signature {
  font-size: 12px;
  overflow-wrap: anywhere;
}

.linked-meta {
  margin-top: 4px;
  font-size: 12px;
  overflow-wrap: anywhere;
}

.linked-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 8px;
}

.mono {
  font-family: var(--font-mono);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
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

.row-error {
  margin-top: 4px;
  font-size: 12px;
}

.notes {
  font-size: 12px;
}

.frozen-note {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-top: 4px;
  font-size: 12px;
  color: var(--accent-ink);
}

.frozen-note::before {
  content: "";
  width: 6px;
  height: 6px;
  border-radius: 2px;
  background: var(--accent);
}

.table-wrap {
  margin-top: 16px;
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
  vertical-align: top;
}

th {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-3);
  background: var(--surface-2);
}

tbody tr:hover td {
  background: var(--surface-2);
}

tbody tr:last-child td {
  border-bottom: none;
}

.edit-cell {
  display: flex;
  gap: 8px;
  align-items: center;
}

.edit-cell .edit-input {
  width: 96px;
  padding: 4px 8px;
  border: 1px solid var(--border-strong);
  border-radius: var(--radius-control);
  background: var(--surface);
  color: var(--text);
  font-family: var(--font-mono);
  font-size: 12px;
}

.freeze-toggle {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  font-size: 13px;
  color: var(--text-2);
  white-space: nowrap;
}

.freeze-toggle input {
  accent-color: var(--accent);
}

.field {
  display: block;
  margin: 0 0 4px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-2);
}

input[type="text"] {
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

input:focus {
  border-color: var(--accent);
}

.save-row {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px;
  margin-top: 16px;
}

.save-row .grow {
  flex: 1 1 200px;
}

.save-row label {
  margin-top: 0;
}

.load-row {
  margin-top: 16px;
}

.load-row input {
  max-width: 240px;
}

.table-list {
  margin: 16px 0 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 8px;
}

.table-list li {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--surface-2);
}

.table-actions {
  display: flex;
  gap: 8px;
}

.empty {
  margin: 12px 0 0;
}
</style>
