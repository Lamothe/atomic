const { contextBridge, ipcRenderer, webUtils } = require('electron');

let sourcesHandler;
ipcRenderer.on('atomic-downloader:add-sources', (_event, sources) => {
  if (sourcesHandler) sourcesHandler(sources);
});

contextBridge.exposeInMainWorld('downloader', {
  showTransferMenu: (action, x, y) => ipcRenderer.invoke('atomic-downloader:transfer-menu', action, x, y),
  pickTorrentFiles: () => ipcRenderer.invoke('atomic-downloader:pick-torrents'),
  pickDownloadFolder: (defaultPath) => ipcRenderer.invoke('atomic-downloader:pick-download-folder', defaultPath),
  openPath: (path) => ipcRenderer.invoke('atomic-downloader:open-path', path),
  getPathForFile: (file) => webUtils.getPathForFile(file),
  onAddSources(handler) {
    sourcesHandler = handler;
    ipcRenderer.invoke('atomic-downloader:renderer-ready').then(sources => {
      if (sources.length && sourcesHandler === handler) handler(sources);
    });
    return () => {
      if (sourcesHandler === handler) sourcesHandler = undefined;
    };
  },
});
