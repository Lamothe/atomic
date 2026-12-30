<template>
  <div class="app-shell">
    <header
      v-show="!playingVideo || state.activeService"
      ref="sourceBar"
      class="source-bar"
    >
      <nav
        class="source-tabs"
        aria-label="Video source"
      >
        <button
          v-if="hasLocalVideos"
          type="button"
          class="source-tab"
          :aria-pressed="state.activeService === null"
          @click="openLocal"
        >
          <span class="material-symbols-outlined" aria-hidden="true">folder_open</span>
          Local
        </button>
        <button
          type="button"
          class="source-tab"
          :aria-pressed="state.activeService === 'netflix'"
          @click="openService('netflix')"
        >
          <span class="source-brand brand-netflix">Netflix</span>
        </button>
        <button
          type="button"
          class="source-tab"
          :aria-pressed="state.activeService === 'crunchyroll'"
          @click="openService('crunchyroll')"
        >
          <span class="source-brand brand-crunchyroll">Crunchyroll</span>
        </button>
        <button
          type="button"
          class="source-tab"
          :aria-pressed="state.activeService === 'jellyfin'"
          @click="openService('jellyfin')"
        >
          <span class="source-brand brand-jellyfin">Jellyfin</span>
        </button>
        <button
          type="button"
          class="source-tab"
          :aria-pressed="state.activeService === 'youtube'"
          @click="openService('youtube')"
        >
          <span class="source-brand brand-youtube">YouTube</span>
        </button>
      </nav>
      <div
        v-if="state.activeService"
        class="streaming-controls"
      >
        <button
          type="button"
          aria-label="Back"
          title="Back (Alt+Left)"
          :disabled="!state.canGoBack"
          @click="streaming?.back()"
        >
          <span class="material-symbols-outlined" aria-hidden="true">arrow_back</span>
        </button>
        <button
          type="button"
          aria-label="Forward"
          title="Forward (Alt+Right)"
          :disabled="!state.canGoForward"
          @click="streaming?.forward()"
        >
          <span class="material-symbols-outlined" aria-hidden="true">arrow_forward</span>
        </button>
        <button
          type="button"
          aria-label="Reload"
          title="Reload"
          @click="streaming?.reload()"
        >
          <span class="material-symbols-outlined" aria-hidden="true">refresh</span>
        </button>
        <button
          type="button"
          aria-label="Service home"
          title="Service home (Alt+Home)"
          @click="streaming?.home()"
        >
          <span class="material-symbols-outlined" aria-hidden="true">home</span>
        </button>
      </div>
      <p
        v-if="state.activeService && state.requiresWidevine && state.widevine.state === 'unavailable'"
        class="widevine-notice"
        role="status"
      >
        Protected playback needs the Widevine runtime: run
        <code>Applications/Videos/setup-runtime</code> then
        <code>launch-atomic</code>. Local playback is unaffected.
      </p>
      <p
        v-else-if="state.activeService && state.requiresWidevine && state.widevine.state === 'failed'"
        class="widevine-notice"
        role="alert"
      >
        Widevine setup failed ({{ state.widevine.message }}). Check your
        connection and relaunch — local playback is unaffected.
      </p>
      <p
        v-else-if="state.activeService && state.requiresWidevine && state.widevine.state === 'starting'"
        class="widevine-notice"
        role="status"
      >
        Setting up protected playback…
      </p>
    </header>
    <div class="router-view">
      <RouterView v-slot="{ Component }">
        <component
          :is="Component"
          @library-availability="hasLocalVideos = $event"
          @playback-mode="playingVideo = $event"
        />
      </RouterView>
    </div>
  </div>
</template>

<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from "vue";
import { RouterView } from "vue-router";
import { streamingApi, type StreamingState } from "./services/streaming";

const streaming = streamingApi();
const sourceBar = ref<HTMLElement | null>(null);
const hasLocalVideos = ref(false);
const playingVideo = ref(false);
const state = ref<StreamingState>({
  activeService: null,
  requiresWidevine: false,
  widevine: { state: "starting" },
  canGoBack: false,
  canGoForward: false,
  loading: false,
  title: "",
  url: "",
  error: null,
});

let unsubscribe: (() => void) | undefined;
let resizeObserver: ResizeObserver | undefined;

function sendBounds() {
  if (!streaming || !sourceBar.value) return;
  // A hidden bar has zero height. Guest fullscreen is handled by Electron.
  const top = sourceBar.value.getBoundingClientRect().bottom;
  streaming.setBounds({ top });
}

function openLocal() {
  void streaming?.hide();
}

function openService(serviceId: string) {
  void streaming?.open(serviceId);
}

onMounted(() => {
  if (!streaming) return;
  unsubscribe = streaming.onState(next => {
    state.value = next;
  });
  sendBounds();
  resizeObserver = new ResizeObserver(sendBounds);
  if (sourceBar.value) resizeObserver.observe(sourceBar.value);
  window.addEventListener("resize", sendBounds);
});

onBeforeUnmount(() => {
  unsubscribe?.();
  resizeObserver?.disconnect();
  window.removeEventListener("resize", sendBounds);
});
</script>

<style scoped>
.app-shell {
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--theatre-base);
}

.source-bar {
  flex: none;
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 0.5rem 1rem;
  padding: 0.5rem clamp(1rem, 2.25vw, 2.25rem);
  border-bottom: 1px solid var(--theatre-border);
  background: var(--theatre-panel);
}

.source-tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 0.5rem;
}

.source-tab {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  padding: 0.45rem 0.85rem;
  border: 1px solid var(--theatre-border);
  border-radius: 999px;
  background: var(--theatre-raised);
  color: var(--text);
  font-weight: 600;
  cursor: pointer;
}

.source-tab:hover {
  background: var(--theatre-hover);
}

.source-tab[aria-pressed="true"] {
  border-color: var(--theatre-accent);
  background: var(--theatre-hover);
}

.source-tab:focus-visible,
.streaming-controls button:focus-visible {
  outline: 2px solid var(--theatre-accent);
  outline-offset: 2px;
}

.source-tab .material-symbols-outlined {
  font-size: 1.1rem;
  color: var(--theatre-accent);
}

.source-brand {
  font-weight: 800;
  letter-spacing: 0.01em;
}

.brand-netflix {
  color: #e50914;
}

.brand-crunchyroll {
  color: #f47521;
}

.brand-jellyfin {
  color: #00a4dc;
}

.brand-youtube {
  color: #ff4e61;
}

.streaming-controls {
  display: flex;
  gap: 0.25rem;
}

.streaming-controls button {
  display: grid;
  place-items: center;
  width: 34px;
  height: 34px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: var(--text);
  cursor: pointer;
}

.streaming-controls button:hover:not(:disabled) {
  background: var(--theatre-hover);
}

.streaming-controls button:disabled {
  opacity: 0.4;
  cursor: default;
}

.streaming-controls .material-symbols-outlined {
  font-size: 1.2rem;
}

.widevine-notice {
  margin: 0;
  color: var(--theatre-muted);
  font-size: 0.82rem;
}

.widevine-notice code {
  color: var(--text);
}

.router-view {
  flex: 1;
  min-height: 0;
}
</style>
