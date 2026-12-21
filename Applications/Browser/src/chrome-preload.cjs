const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('atomic', {
  command: (action, payload) => ipcRenderer.invoke('chrome:command', action, payload),
  onState: callback => ipcRenderer.on('chrome:state', (_, state) => callback(state)),
  onFocusAddress: callback => ipcRenderer.on('chrome:focus-address', (_, target) => callback(target)),
  onFocusFind: callback => ipcRenderer.on('chrome:focus-find', () => callback())
});
