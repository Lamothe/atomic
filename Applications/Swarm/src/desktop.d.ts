interface Window {
  swarm: {
    pickTorrentFiles: () => Promise<string[]>;
    openPath: (path: string) => Promise<string>;
    getPathForFile: (file: File) => string | undefined;
    onAddSources: (handler: (sources: string[]) => void) => () => void;
  };
}
