// Sandboxed preload: manage player fullscreen, steer streaming views and
// receive opaque IDs for desktop file opens. The renderer cannot select paths.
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
  playback: {
    setFullscreen: fullscreen => ipcRenderer.invoke('playback:set-fullscreen', fullscreen),
    onFullscreen: callback => {
      const listener = (_event, fullscreen) => callback(fullscreen);
      ipcRenderer.on('playback:fullscreen-changed', listener);
      return () => ipcRenderer.removeListener('playback:fullscreen-changed', listener);
    },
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
