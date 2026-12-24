interface StudioProjectFile { id: string; name: string }

interface Window {
  atomicStudio: {
    pickProjectFile: (mode: 'open' | 'save', suggestedName?: string) => Promise<StudioProjectFile | null>;
    rememberProjectFile: (id: string | null) => Promise<void>;
    restoreProjectFile: (id: string) => Promise<StudioProjectFile | null>;
    onCloseRequest: (close: () => Promise<boolean>) => () => void;
  };
}
