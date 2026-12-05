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

contextBridge.exposeInMainWorld('audioStudio', {
  onCloseRequest(close) {
    closeHandler = close;
    return () => {
      if (closeHandler === close) closeHandler = undefined;
    };
  },
});
