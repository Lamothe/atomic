const { ipcRenderer } = require('electron');

const svgNamespace = 'http://www.w3.org/2000/svg';
const buttons = {
  minimize: ['Minimise window', 'M5 11h6'],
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

  button.addEventListener('click', () => ipcRenderer.send('atomic-window:control', action));
  return button;
}

if (process.isMainFrame) {
  window.addEventListener('DOMContentLoaded', async () => {
    const selector = await ipcRenderer.invoke('atomic-window:controls-target');
    if (!selector) return;

    const target = document.querySelector(selector);
    if (!target) {
      console.error('Could not mount window controls:', selector);
      return;
    }

    const controls = document.createElement('div');
    controls.className = 'atomic-window-controls';
    controls.setAttribute('role', 'group');
    controls.setAttribute('aria-label', 'Window controls');
    controls.append(createButton('minimize'), createButton('close'));
    target.append(controls);
    document.documentElement.classList.add('atomic-client-window');
  }, { once: true });
}
