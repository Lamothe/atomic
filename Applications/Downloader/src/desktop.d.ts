interface Window {
  downloader: {
    showTransferMenu: (action: 'start' | 'stop' | null, x: number, y: number) =>
      Promise<'start' | 'stop' | 'delete' | null>;
    pickTorrentFiles: () => Promise<string[]>;
    pickDownloadFolder: (defaultPath: string) => Promise<string | null>;
    openPath: (path: string) => Promise<string>;
    getPathForFile: (file: File) => string | undefined;
    onAddSources: (handler: (sources: string[]) => void) => () => void;
  };
}
