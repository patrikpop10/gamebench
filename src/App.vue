<script setup lang="ts">
import ScannerView from "./components/ScannerView.vue";
import WatchlistView from "./components/WatchlistView.vue";
import DecompilerView from "./components/DecompilerView.vue";
import { nav } from "./lib/navigation";
</script>

<template>
  <main class="shell">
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

    <ScannerView v-show="nav.activeView === 'scanner'" />
    <WatchlistView v-show="nav.activeView === 'watchlist'" />
    <DecompilerView v-show="nav.activeView === 'decompiler'" />
  </main>
</template>

<style scoped>
.shell {
  max-width: 1180px;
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
  cursor: pointer;
  opacity: 0.7;
  transition: opacity 0.15s ease, background 0.15s ease;
}

.tab:hover {
  opacity: 1;
}

.tab.active {
  background: #4f6ef7;
  color: #fff;
  opacity: 1;
}
</style>
