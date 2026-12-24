// Sandboxed preload: the renderer may only ask the main process to show,
// hide and steer the embedded streaming views. It gets no other bridge.
const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('atomicVideos', {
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
