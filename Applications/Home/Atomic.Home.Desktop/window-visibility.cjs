const { contextBridge, ipcRenderer } = require('electron');
const channel = 'atomic-home:window-visibility';

contextBridge.exposeInMainWorld('atomicHomeWindow', {
  watchVisibility(onChange) {
    let waitingForInitial = true;
    const onVisibility = (_event, visible) => {
      waitingForInitial = false;
      onChange(visible);
    };
    ipcRenderer.on(channel, onVisibility);
    ipcRenderer.invoke(channel).then(visible => {
      if (waitingForInitial) onChange(visible);
    }).catch(error => console.error('Could not read ATOMIC Home window visibility', error));
    return () => {
      waitingForInitial = false;
      ipcRenderer.removeListener(channel, onVisibility);
    };
  },
});
