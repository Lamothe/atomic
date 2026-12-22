import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { app, BrowserWindow } from 'electron';

const layout = readFileSync(new URL('./window.css', import.meta.url), 'utf8');
const preload = fileURLToPath(new URL('./controls.cjs', import.meta.url));
const controlsChannel = 'atomic-window:control';
const headerChannel = 'atomic-window:header';
const headerHeight = 46;
const overlayHeight = 32;

export function appTitleBarHeight() {
  return process.platform === 'linux' && (
    process.env.XDG_CURRENT_DESKTOP?.split(':').includes('ATOMIC') ||
    process.env.ATOMIC_SERVER_DECORATIONS === '1'
  ) ? headerHeight : 0;
}

export function createAppWindow(options, { origin, color = options.backgroundColor, symbolColor, reload = false }) {
  const linux = process.platform === 'linux';
  const titleBarHeight = appTitleBarHeight();
  const atomic = titleBarHeight > 0;
  const chromeOptions = atomic ? { frame: false } : linux ? {
    titleBarStyle: 'hidden',
    titleBarOverlay: { color, symbolColor, height: overlayHeight },
  } : {};
  const window = new BrowserWindow({ ...options, ...chromeOptions });
  const contents = window.webContents;

  if (linux) {
    const theme = atomic ? `:root { --atomic-control-height: ${titleBarHeight}px; }` : '';
    contents.on('dom-ready', () => {
      if (contents.getURL().startsWith(origin + '/')) {
        void contents.insertCSS(theme + layout).catch(error => {
          if (!contents.isDestroyed()) console.error('Could not style window controls', error);
        });
      }
    });
  }

  if (atomic) {
    const session = contents.session;
    const id = session.registerPreloadScript({
      type: 'frame',
      filePath: preload,
      includeGlobs: [origin + '/*'],
    });
    const isAppFrame = event => event.senderFrame === contents.mainFrame &&
      event.senderFrame?.url.startsWith(origin + '/');
    contents.ipc.handle(headerChannel, event => isAppFrame(event)
      ? { title: options.title || app.getName(), reload }
      : null);
    contents.ipc.on(controlsChannel, (event, action) => {
      if (!isAppFrame(event)) return;
      if (action === 'minimize') window.minimize();
      if (action === 'close') window.close();
      if (action === 'reload' && reload) contents.reload();
    });
    contents.once('destroyed', () => session.unregisterPreloadScript(id));
  }

  if (reload) {
    contents.on('before-input-event', (event, input) => {
      const reloadModifier = process.platform === 'darwin'
        ? input.meta && !input.control
        : input.control && !input.meta;
      const reloadKey = input.key.toLowerCase() === 'r' && reloadModifier;
      const refreshKey = input.key === 'F5' && !input.control && !input.meta;
      if (input.type === 'keyDown' && !input.alt && !input.shift && (reloadKey || refreshKey)) {
        event.preventDefault();
        if (!input.isAutoRepeat) contents.reload();
      }
    });
  }

  return window;
}
