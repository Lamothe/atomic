const { ipcRenderer } = require('electron');

if (process.isMainFrame) {
  window.addEventListener('DOMContentLoaded', () => {
    const controls = document.createElement('div');
    controls.className = 'atomic-window-controls';
    controls.setAttribute('role', 'group');
    controls.setAttribute('aria-label', 'Window controls');

    for (const [action, label, icon] of [
      ['minimize', 'Minimise window', '−'],
      ['close', 'Close window', '×'],
    ]) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = icon;
      button.title = label;
      button.setAttribute('aria-label', label);
      button.addEventListener('click', () => ipcRenderer.send('atomic-window:control', action));
      controls.append(button);
    }

    document.documentElement.classList.add('atomic-client-window');
    document.body.append(controls);
  }, { once: true });
}
