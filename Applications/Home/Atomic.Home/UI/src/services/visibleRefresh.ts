import { onMounted, onUnmounted } from "vue";

const refreshIntervalMs = 10 * 60_000;

declare global {
  interface Window {
    atomicHomeWindow?: { watchVisibility(onChange: (visible: boolean) => void): () => void };
  }
}

export function useVisibleRefresh(load: (signal: AbortSignal) => Promise<void>) {
  const lifetime = new AbortController();
  let inFlight: Promise<void> | undefined;
  let timer: number | undefined;
  let visible = false;
  let stopWatching: (() => void) | undefined;

  function refresh(): Promise<void> {
    if (lifetime.signal.aborted || !visible) return Promise.resolve();
    return inFlight ??= load(lifetime.signal).finally(() => { inFlight = undefined; });
  }

  function refreshInBackground() { void refresh(); }

  function setVisible(next: boolean) {
    if (visible === next) return;
    visible = next;
    window.clearInterval(timer);
    if (!visible) return;
    refreshInBackground();
    timer = window.setInterval(refreshInBackground, refreshIntervalMs);
  }

  function onVisibilityChange() { setVisible(!document.hidden); }

  onMounted(() => {
    window.addEventListener("focus", refreshInBackground);
    if (window.atomicHomeWindow) {
      stopWatching = window.atomicHomeWindow.watchVisibility(setVisible);
    } else {
      document.addEventListener("visibilitychange", onVisibilityChange);
      onVisibilityChange();
    }
  });

  onUnmounted(() => {
    lifetime.abort();
    window.clearInterval(timer);
    stopWatching?.();
    document.removeEventListener("visibilitychange", onVisibilityChange);
    window.removeEventListener("focus", refreshInBackground);
  });

  return refresh;
}
