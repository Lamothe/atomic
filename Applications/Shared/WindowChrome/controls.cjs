const { ipcRenderer } = require('electron');

const svgNamespace = 'http://www.w3.org/2000/svg';
const buttons = {
  reload: ['Reload', 'M14.5 2.5v4h-4 M14.5 6.5a6.5 6.5 0 1 0-.4 5'],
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
    const config = await ipcRenderer.invoke('atomic-window:header');
    if (!config) return;
    document.documentElement.classList.add('atomic-client-window');

    const controls = document.createElement('div');
    controls.className = 'atomic-window-controls';
    controls.setAttribute('role', 'group');
    controls.setAttribute('aria-label', 'Window controls');
    if (config.reload) controls.append(createButton('reload'));
    controls.append(createButton('minimize'), createButton('close'));
    if (config.controlsTarget) {
      const target = document.querySelector(config.controlsTarget);
      if (target) target.append(controls);
      else console.error('Could not mount window controls:', config.controlsTarget);
      return;
    }

    const header = document.createElement('div');
    header.className = 'atomic-window-header';
    const title = document.createElement('span');
    title.className = 'atomic-window-title';
    title.textContent = config.title;
    header.append(title, controls);
    document.body.prepend(header);
  }, { once: true });
}
