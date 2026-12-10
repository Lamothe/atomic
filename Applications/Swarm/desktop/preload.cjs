const { contextBridge, ipcRenderer, webUtils } = require('electron');

let sourcesHandler;
ipcRenderer.on('swarm:add-sources', (_event, sources) => {
  if (sourcesHandler) sourcesHandler(sources);
});

contextBridge.exposeInMainWorld('swarm', {
  showTransferMenu: (action, x, y) => ipcRenderer.invoke('swarm:transfer-menu', action, x, y),
  pickTorrentFiles: () => ipcRenderer.invoke('swarm:pick-torrents'),
  pickDownloadFolder: (defaultPath) => ipcRenderer.invoke('swarm:pick-download-folder', defaultPath),
  openPath: (path) => ipcRenderer.invoke('swarm:open-path', path),
  getPathForFile: (file) => webUtils.getPathForFile(file),
  onAddSources(handler) {
    sourcesHandler = handler;
    ipcRenderer.invoke('swarm:renderer-ready').then(sources => {
      if (sources.length && sourcesHandler === handler) handler(sources);
    });
    return () => {
      if (sourcesHandler === handler) sourcesHandler = undefined;
    };
  },
});
