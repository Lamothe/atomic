const { contextBridge, ipcRenderer } = require('electron');

let closeHandler;
ipcRenderer.on('studio:close-request', async () => {
  let allowed = false;
  try {
    allowed = closeHandler ? await closeHandler() : true;
  } catch (error) {
    console.error('ATOMIC Studio could not save the draft before closing', error);
  }
  ipcRenderer.send('studio:close-reply', allowed);
});

contextBridge.exposeInMainWorld('atomicStudio', {
  pickProjectFile: (mode, suggestedName) => ipcRenderer.invoke('studio:pick-project-file', mode, suggestedName),
  rememberProjectFile: id => ipcRenderer.invoke('studio:remember-project-file', id),
  restoreProjectFile: id => ipcRenderer.invoke('studio:restore-project-file', id),
  onCloseRequest(close) {
    closeHandler = close;
    return () => {
      if (closeHandler === close) closeHandler = undefined;
    };
  },
});
