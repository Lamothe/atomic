const { ipcRenderer } = require('electron');

const svgNamespace = 'http://www.w3.org/2000/svg';
const buttons = {
  reload: ['Reload', 'M14.5 2.5v4h-4 M14.5 6.5a6.5 6.5 0 1 0-.4 5'],
  minimize: ['Minimise window', 'M5 11h6'],
  maximize: ['Maximise window (unavailable)', 'M6 6h4v4H6z'],
  close: ['Close window', 'm5 5 6 6m0-6-6 6'],
};

function createButton(action) {
  const [label, shape] = buttons[action];
  const button = document.createElement('button');
  button.type = 'button';
  button.dataset.action = action;
  button.title = label;
  button.setAttribute('aria-label', label);

  const icon = document.createElementNS(svgNamespace, 'svg');
  icon.setAttribute('viewBox', '0 0 16 16');
  icon.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS(svgNamespace, 'path');
  path.setAttribute('d', shape);
  icon.append(path);
  button.append(icon);

  // ATOMIC uses the full work area by default and manages tiling itself.
  if (action === 'maximize') button.disabled = true;
  else button.addEventListener('click', () => ipcRenderer.send('atomic-window:control', action));
  return button;
}

if (process.isMainFrame) {
  window.addEventListener('DOMContentLoaded', async () => {
    document.documentElement.classList.add('atomic-client-window');
    const config = await ipcRenderer.invoke('atomic-window:header');
    if (!config) return;

    const header = document.createElement('div');
    header.className = 'atomic-window-header';
    const title = document.createElement('span');
    title.className = 'atomic-window-title';
    title.textContent = config.title;
    const controls = document.createElement('div');
    controls.className = 'atomic-window-controls';
    controls.setAttribute('role', 'group');
    controls.setAttribute('aria-label', 'Window controls');
    if (config.reload) controls.append(createButton('reload'));
    controls.append(createButton('minimize'), createButton('maximize'), createButton('close'));
    header.append(title, controls);
    document.body.prepend(header);
  }, { once: true });
}
