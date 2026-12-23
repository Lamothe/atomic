const { ipcRenderer } = require('electron');

// Keep external navigation blocked. Only real link clicks can ask the main process to open a magnet.
function openMagnet(event) {
  if (!event.isTrusted || event.button !== (event.type === 'click' ? 0 : 1)) return;
  const link = event.composedPath().find(node => node instanceof HTMLAnchorElement || node instanceof HTMLAreaElement);
  if (!link || !/^magnet:\?/i.test(link.href)) return;
  event.preventDefault();
  ipcRenderer.send('page:open-magnet', link.href);
}

window.addEventListener('click', openMagnet, true);
window.addEventListener('auxclick', openMagnet, true);
