const { contextBridge, ipcRenderer } = require('electron');

if (process.isMainFrame) {
  contextBridge.exposeInMainWorld('slicer', {
    exportGcode: request => ipcRenderer.invoke('slicer:export', request),
    cancelExport: () => ipcRenderer.invoke('slicer:cancel'),
    onProgress: callback => {
      const listener = (_event, value) => callback(value);
      ipcRenderer.on('slicer:progress', listener);
      return () => ipcRenderer.off('slicer:progress', listener);
    },
  });
}
