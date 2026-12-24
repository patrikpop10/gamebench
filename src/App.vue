<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from "vue";
import {
  call,
  onEvent,
  type AppInfo,
  type PingResult,
  type TickEvent,
} from "./lib/bridge";
import ScannerView from "./components/ScannerView.vue";
import WatchlistView from "./components/WatchlistView.vue";
import DecompilerView from "./components/DecompilerView.vue";
import { nav } from "./lib/navigation";

const info = ref<AppInfo | null>(null);
const infoError = ref("");

const pingState = ref<"idle" | "pending" | "ok" | "error">("idle");
const pingMessage = ref("");

const echoInput = ref("hello from Vue");
const echoOutput = ref("");
const echoError = ref("");
const echoPending = ref(false);

const tickerRunning = ref(false);
const tickerPending = ref(false);
const ticks = ref<TickEvent[]>([]);
const eventError = ref("");

let unlistenTick: (() => void) | null = null;

function toMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

async function loadInfo(): Promise<void> {
  try {
    info.value = await call<AppInfo>("app.info");
    infoError.value = "";
  } catch (error) {
    info.value = null;
    infoError.value = toMessage(error);
  }
}

async function ping(): Promise<void> {
  pingState.value = "pending";
  pingMessage.value = "";
  try {
    const started = performance.now();
    const result = await call<PingResult>("app.ping");
    const ms = Math.round((performance.now() - started) * 10) / 10;
    pingState.value = result.pong ? "ok" : "error";
    pingMessage.value = `pong · ${ms} ms · ${result.timeUtc}`;
  } catch (error) {
    pingState.value = "error";
    pingMessage.value = toMessage(error);
  }
}

async function sendEcho(): Promise<void> {
  echoPending.value = true;
  echoError.value = "";
  echoOutput.value = "";
  try {
    const result = await call<unknown>("app.echo", {
      message: echoInput.value,
      sentAt: new Date().toISOString(),
    });
    echoOutput.value = JSON.stringify(result, null, 2);
  } catch (error) {
    echoError.value = toMessage(error);
  } finally {
    echoPending.value = false;
  }
}

async function setTicker(run: boolean): Promise<void> {
  tickerPending.value = true;
  eventError.value = "";
  try {
    await call<{ running: boolean }>(
      run ? "demo.startTicker" : "demo.stopTicker",
    );
    tickerRunning.value = run;
  } catch (error) {
    eventError.value = toMessage(error);
  } finally {
    tickerPending.value = false;
  }
}

function formatTime(iso: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime())
    ? iso
    : date.toLocaleTimeString([], {
        hour: "2-digit",
        minute: "2-digit",
        second: "2-digit",
      });
}

onMounted(async () => {
  try {
    unlistenTick = await onEvent<TickEvent>("demo.tick", (payload) => {
      ticks.value = [payload, ...ticks.value].slice(0, 14);
    });
  } catch (error) {
    eventError.value = toMessage(error);
  }

  await loadInfo();
});

onBeforeUnmount(() => {
  unlistenTick?.();
  unlistenTick = null;
  if (tickerRunning.value) {
    void call("demo.stopTicker").catch(() => undefined);
  }
});
</script>

<template>
  <main class="shell">
    <nav class="view-tabs" aria-label="GameBench views">
      <button
        class="tab"
        :class="{ active: nav.activeView === 'bridge' }"
        @click="nav.activeView = 'bridge'"
      >
        Bridge demo
      </button>
      <button
        class="tab"
        :class="{ active: nav.activeView === 'scanner' }"
        @click="nav.activeView = 'scanner'"
      >
        Memory scanner
      </button>
      <button
        class="tab"
        :class="{ active: nav.activeView === 'watchlist' }"
        @click="nav.activeView = 'watchlist'"
      >
        Watchlist
      </button>
      <button
        class="tab"
        :class="{ active: nav.activeView === 'decompiler' }"
        @click="nav.activeView = 'decompiler'"
      >
        Decompiler
      </button>
    </nav>

    <div v-show="nav.activeView === 'bridge'" class="bridge-view">
    <header class="hero">
      <div>
        <p class="eyebrow">GameBench · M0 bridge</p>
        <h1>Tauri <span class="arrow">⇄</span> C# <span class="arrow">·</span> Vue</h1>
        <p class="lede">
          C# runs in-process behind Tauri via <code>hostfxr</code>. Requests are
          JSON through <code>dotnet_invoke</code>; events flow back into Vue as
          Tauri events. No HTTP server, no sidecar process.
        </p>
      </div>
      <span
        class="chip"
        :class="info ? 'chip-ok' : infoError ? 'chip-bad' : 'chip-idle'"
      >
        {{ info ? "backend connected" : infoError ? "backend error" : "connecting…" }}
      </span>
    </header>

    <section class="grid">
      <article class="card">
        <div class="card-head">
          <h2>Backend</h2>
          <button class="ghost" :disabled="pingState === 'pending'" @click="loadInfo">
            Refresh
          </button>
        </div>

        <dl v-if="info" class="facts">
          <div><dt>Runtime</dt><dd>{{ info.runtime }}</dd></div>
          <div><dt>.NET</dt><dd>{{ info.dotnetVersion }}</dd></div>
          <div><dt>OS</dt><dd>{{ info.os }}</dd></div>
          <div>
            <dt>Process</dt>
            <dd>{{ info.architecture }} · pid {{ info.processId }}</dd>
          </div>
        </dl>
        <p v-else-if="infoError" class="error">{{ infoError }}</p>
        <p v-else class="muted">Waiting for C# backend…</p>

        <div class="actions">
          <button
            class="primary"
            :disabled="pingState === 'pending'"
            @click="ping"
          >
            {{ pingState === "pending" ? "Pinging…" : "Ping C#" }}
          </button>
          <span
            v-if="pingMessage"
            class="result"
            :class="pingState === 'ok' ? 'ok' : 'bad'"
          >
            {{ pingMessage }}
          </span>
        </div>
      </article>

      <article class="card">
        <h2>Request → C# → UI</h2>
        <label class="field" for="echo-input">Message</label>
        <input
          id="echo-input"
          v-model="echoInput"
          type="text"
          spellcheck="false"
          @keyup.enter="sendEcho"
        />
        <div class="actions">
          <button class="primary" :disabled="echoPending" @click="sendEcho">
            {{ echoPending ? "Sending…" : "Echo via C#" }}
          </button>
        </div>
        <p v-if="echoError" class="error">{{ echoError }}</p>
        <pre v-if="echoOutput" class="output">{{ echoOutput }}</pre>
      </article>

      <article class="card event-card">
        <div class="card-head">
          <h2>Events from C#</h2>
          <div class="ticker-actions">
            <button
              class="primary"
              :disabled="tickerPending || tickerRunning"
              @click="setTicker(true)"
            >
              Start ticker
            </button>
            <button
              class="ghost"
              :disabled="tickerPending || !tickerRunning"
              @click="setTicker(false)"
            >
              Stop
            </button>
          </div>
        </div>

        <p class="muted">
          C# emits <code>demo.tick</code> every 500 ms via
          <code>BridgeRuntime.Emit</code>; Rust forwards it to Vue with
          <code>onEvent</code>.
        </p>
        <p v-if="eventError" class="error">{{ eventError }}</p>

        <ol v-if="ticks.length" class="ticks">
          <li v-for="tick in ticks" :key="tick.count">
            <span class="tick-count">#{{ tick.count }}</span>
            <span class="muted">{{ formatTime(tick.timeUtc) }}</span>
          </li>
        </ol>
        <p v-else class="muted tick-empty">
          {{ tickerRunning ? "Waiting for first tick…" : "Ticker stopped — start it to see live events." }}
        </p>
      </article>
    </section>

    <footer class="foot">
      Bridge API: <code>call&lt;T&gt;(method, params?)</code> ·
      <code>onEvent&lt;T&gt;(name, handler)</code> · add handlers in
      <code>src-dotnet/GameBench.Backend/BackendHandlers.cs</code>
    </footer>
    </div>

    <ScannerView v-show="nav.activeView === 'scanner'" />
    <WatchlistView v-show="nav.activeView === 'watchlist'" />
    <DecompilerView v-show="nav.activeView === 'decompiler'" />
  </main>
</template>

<style scoped>
.shell {
  max-width: 1080px;
  margin: 0 auto;
  padding: 40px 28px 32px;
}

.view-tabs {
  display: flex;
  gap: 6px;
  margin-bottom: 24px;
  padding: 4px;
  width: fit-content;
  border: 1px solid rgba(148, 163, 184, 0.32);
  border-radius: 12px;
  background: rgba(255, 255, 255, 0.55);
}

.tab {
  padding: 8px 14px;
  border: none;
  border-radius: 8px;
  background: transparent;
  color: inherit;
  font-weight: 600;
  opacity: 0.7;
}

.tab:hover {
  opacity: 1;
}

.tab.active {
  background: #4f6ef7;
  color: #fff;
  opacity: 1;
}

.hero {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 24px;
  margin-bottom: 28px;
}

.eyebrow {
  margin: 0 0 8px;
  font-size: 0.78rem;
  font-weight: 650;
  letter-spacing: 0.12em;
  text-transform: uppercase;
  color: #4a62b8;
}

h1 {
  margin: 0 0 10px;
  font-size: clamp(1.9rem, 3vw, 2.5rem);
  line-height: 1.12;
  letter-spacing: -0.03em;
}

.arrow {
  color: #4f6ef7;
  font-weight: 500;
}

.lede {
  max-width: 640px;
  margin: 0;
  color: #52607a;
}

code {
  font-family: "JetBrains Mono", "SFMono-Regular", Consolas, monospace;
  font-size: 0.9em;
  padding: 0.1em 0.35em;
  border-radius: 5px;
  background: rgba(79, 110, 247, 0.1);
}

.chip {
  flex: 0 0 auto;
  margin-top: 4px;
  padding: 6px 12px;
  border-radius: 999px;
  font-size: 0.8rem;
  font-weight: 600;
  white-space: nowrap;
}

.chip-idle {
  background: rgba(100, 116, 139, 0.16);
  color: #52607a;
}

.chip-ok {
  background: rgba(16, 185, 129, 0.16);
  color: #087e5d;
}

.chip-bad {
  background: rgba(239, 68, 68, 0.15);
  color: #b42318;
}

.grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 18px;
}

.card {
  padding: 20px 22px;
  border: 1px solid rgba(148, 163, 184, 0.32);
  border-radius: 16px;
  background: rgba(255, 255, 255, 0.74);
  box-shadow: 0 14px 40px rgba(30, 41, 59, 0.06);
  backdrop-filter: blur(12px);
}

.event-card {
  grid-column: 1 / -1;
}

.card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 10px;
}

h2 {
  margin: 0 0 14px;
  font-size: 1.05rem;
  letter-spacing: -0.01em;
}

.card-head h2 {
  margin: 0;
}

.facts {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px 18px;
  margin: 0 0 16px;
}

.facts div {
  min-width: 0;
}

dt {
  font-size: 0.72rem;
  font-weight: 650;
  letter-spacing: 0.08em;
  text-transform: uppercase;
  color: #75839c;
}

dd {
  margin: 2px 0 0;
  overflow-wrap: anywhere;
  font-size: 0.9rem;
}

.actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
  margin-top: 14px;
}

button {
  cursor: pointer;
  border: 1px solid transparent;
  border-radius: 9px;
  padding: 8px 14px;
  font-weight: 600;
  transition: background 0.15s ease, border-color 0.15s ease, opacity 0.15s ease;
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

.field {
  display: block;
  margin-bottom: 6px;
  font-size: 0.78rem;
  font-weight: 650;
  color: #75839c;
}

input {
  width: 100%;
  padding: 10px 12px;
  border: 1px solid rgba(148, 163, 184, 0.5);
  border-radius: 9px;
  background: rgba(255, 255, 255, 0.8);
  color: inherit;
  outline: none;
}

input:focus {
  border-color: #4f6ef7;
  box-shadow: 0 0 0 3px rgba(79, 110, 247, 0.15);
}

.result {
  font-size: 0.85rem;
  overflow-wrap: anywhere;
}

.ok {
  color: #087e5d;
}

.bad {
  color: #b42318;
}

.error {
  margin: 12px 0 0;
  color: #b42318;
  font-size: 0.88rem;
  overflow-wrap: anywhere;
}

.muted {
  color: #62708a;
  font-size: 0.9rem;
}

.output {
  margin: 14px 0 0;
  padding: 12px 14px;
  overflow: auto;
  max-height: 190px;
  border-radius: 10px;
  background: #121a2d;
  color: #dbe4ff;
  font-family: "JetBrains Mono", "SFMono-Regular", Consolas, monospace;
  font-size: 0.82rem;
  line-height: 1.45;
}

.ticker-actions {
  display: flex;
  gap: 8px;
}

.ticks {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(130px, 1fr));
  gap: 8px;
  margin: 14px 0 0;
  padding: 0;
  list-style: none;
}

.ticks li {
  display: flex;
  flex-direction: column;
  padding: 8px 10px;
  border: 1px solid rgba(148, 163, 184, 0.35);
  border-radius: 9px;
  background: rgba(255, 255, 255, 0.55);
  font-size: 0.8rem;
}

.tick-count {
  font-weight: 650;
  color: #4f6ef7;
}

.tick-empty {
  margin-top: 14px;
}

.foot {
  margin-top: 22px;
  color: #8592a8;
  font-size: 0.8rem;
  text-align: center;
}

@media (max-width: 760px) {
  .hero {
    flex-direction: column;
  }

  .grid {
    grid-template-columns: 1fr;
  }
}

@media (prefers-color-scheme: dark) {
  .view-tabs {
    background: rgba(20, 27, 45, 0.72);
    border-color: rgba(122, 140, 175, 0.25);
  }

  .eyebrow {
    color: #9db0ff;
  }

  .lede,
  .muted,
  .foot,
  .field,
  dt {
    color: #9aa8c2;
  }

  code {
    background: rgba(120, 140, 255, 0.16);
  }

  .card {
    background: rgba(20, 27, 45, 0.72);
    border-color: rgba(122, 140, 175, 0.25);
    box-shadow: 0 14px 44px rgba(0, 0, 0, 0.28);
  }

  .chip-idle {
    color: #aebbd4;
  }

  .chip-ok {
    color: #6ee7b7;
  }

  .chip-bad {
    color: #fca5a5;
  }

  .ok {
    color: #6ee7b7;
  }

  .bad,
  .error {
    color: #fca5a5;
  }

  input,
  .ticks li {
    background: rgba(12, 17, 29, 0.7);
    border-color: rgba(122, 140, 175, 0.35);
  }

  .ghost {
    border-color: rgba(122, 140, 175, 0.4);
  }
}
</style>
