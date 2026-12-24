<script setup lang="ts">
import ScannerView from "./components/ScannerView.vue";
import WatchlistView from "./components/WatchlistView.vue";
import DecompilerView from "./components/DecompilerView.vue";
import { nav } from "./lib/navigation";
</script>

<template>
  <main class="shell">
    <header class="topbar">
      <span class="wordmark">GameBench</span>
      <nav class="view-tabs" aria-label="GameBench views">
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
    </header>

    <ScannerView v-show="nav.activeView === 'scanner'" />
    <WatchlistView v-show="nav.activeView === 'watchlist'" />
    <DecompilerView v-show="nav.activeView === 'decompiler'" />
  </main>
</template>

<style scoped>
.shell {
  max-width: 1440px;
  margin: 0 auto;
  padding: 0 32px 32px;
}

.topbar {
  display: flex;
  align-items: center;
  gap: 32px;
  height: 56px;
  margin-bottom: 24px;
  border-bottom: 1px solid var(--border);
}

.wordmark {
  font-size: 16px;
  font-weight: 600;
  color: var(--text);
}

.view-tabs {
  display: flex;
  align-items: stretch;
  gap: 20px;
  height: 100%;
}

.tab {
  position: relative;
  padding: 0 2px;
  border: none;
  background: transparent;
  color: var(--text-2);
  font-size: 14px;
  font-weight: 500;
  transition: color 140ms var(--ease);
}

.tab:hover {
  color: var(--text);
}

.tab.active {
  color: var(--text);
}

.tab.active::after {
  content: "";
  position: absolute;
  left: 0;
  right: 0;
  bottom: 0;
  height: 2px;
  background: var(--accent);
  border-radius: 1px;
}

@media (max-width: 760px) {
  .shell {
    padding: 0 16px 24px;
  }

  .topbar {
    gap: 16px;
    overflow-x: auto;
  }

  .view-tabs {
    gap: 16px;
  }
}
</style>
