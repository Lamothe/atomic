export type WidevineState =
  | { state: "starting" }
  | { state: "ready"; version: string }
  | { state: "unavailable"; reason: string }
  | { state: "failed"; message: string };

export interface StreamingState {
  activeService: string | null;
  requiresWidevine: boolean;
  widevine: WidevineState;
  canGoBack: boolean;
  canGoForward: boolean;
  loading: boolean;
  title: string;
  url: string;
  error: string | null;
}

interface StreamingApi {
  open: (serviceId: string) => Promise<void>;
  hide: () => Promise<void>;
  back: () => Promise<void>;
  forward: () => Promise<void>;
  reload: () => Promise<void>;
  home: () => Promise<void>;
  setBounds: (bounds: { top: number }) => void;
  onState: (callback: (state: StreamingState) => void) => () => void;
}

declare global {
  interface Window {
    atomicVideos?: {
      streaming: StreamingApi;
      playback: {
        setFullscreen: (fullscreen: boolean) => Promise<void>;
        onFullscreen: (callback: (fullscreen: boolean) => void) => () => void;
      };
      onOpenFile: (callback: (id: string) => void) => void;
    };
  }
}

export function streamingApi(): StreamingApi | undefined {
  return window.atomicVideos?.streaming;
}
