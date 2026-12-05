const { contextBridge, ipcRenderer, webUtils } = require('electron');

let sourcesHandler;
ipcRenderer.on('swarm:add-sources', (_event, sources) => {
  if (sourcesHandler) sourcesHandler(sources);
});

contextBridge.exposeInMainWorld('swarm', {
  pickTorrentFiles: () => ipcRenderer.invoke('swarm:pick-torrents'),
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
