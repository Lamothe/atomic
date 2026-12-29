// Sandboxed preload: steer the embedded streaming views and receive opaque
// IDs for files opened by the desktop. The renderer cannot select paths.
const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('atomicVideos', {
  onOpenFile: callback => {
    const take = async () => {
      const id = await ipcRenderer.invoke('playback:take-open-file');
      if (id) callback(id);
    };
    ipcRenderer.on('playback:open-file-available', take);
    void take(); // Also deliver an open request made before the renderer was ready.
  },
  streaming: {
    open: serviceId => ipcRenderer.invoke('streaming:open', serviceId),
    hide: () => ipcRenderer.invoke('streaming:hide'),
    back: () => ipcRenderer.invoke('streaming:back'),
    forward: () => ipcRenderer.invoke('streaming:forward'),
    reload: () => ipcRenderer.invoke('streaming:reload'),
    home: () => ipcRenderer.invoke('streaming:home'),
    setBounds: bounds => ipcRenderer.send('streaming:set-bounds', bounds),
    onState: callback => {
      const listener = (_event, state) => callback(state);
      ipcRenderer.on('streaming:state', listener);
      return () => ipcRenderer.removeListener('streaming:state', listener);
    },
  },
});
