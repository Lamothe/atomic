import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { BrowserWindow } from 'electron';

const layout = readFileSync(new URL('./window.css', import.meta.url), 'utf8');
const preload = fileURLToPath(new URL('./controls.cjs', import.meta.url));
const controlsChannel = 'atomic-window:control';
const targetChannel = 'atomic-window:controls-target';

// Only for apps whose content occupies the title-bar row. Standard windows
// should use BrowserWindow directly and let the platform draw their frame.
export function createInlineControlsWindow(options, { origin, color = options.backgroundColor, symbolColor, controlsTarget }) {
  if (!controlsTarget) throw new TypeError('Inline window controls need a mount point');

  const linux = process.platform === 'linux';
  const atomic = linux && (
    process.env.XDG_CURRENT_DESKTOP?.split(':').includes('ATOMIC') ||
    process.env.ATOMIC_SERVER_DECORATIONS === '1'
  );
  const chromeOptions = atomic ? { frame: false } : linux ? {
    titleBarStyle: 'hidden',
    titleBarOverlay: { color, symbolColor, height: 32 },
  } : {};
  const window = new BrowserWindow({ ...options, ...chromeOptions });
  if (!atomic) return window;

  const contents = window.webContents;
  contents.on('dom-ready', () => {
    if (contents.getURL().startsWith(origin + '/')) {
      void contents.insertCSS(layout).catch(error => {
        if (!contents.isDestroyed()) console.error('Could not style window controls', error);
      });
    }
  });

  const session = contents.session;
  const id = session.registerPreloadScript({
    type: 'frame',
    filePath: preload,
    includeGlobs: [origin + '/*'],
  });
  const isAppFrame = event => event.senderFrame === contents.mainFrame &&
    event.senderFrame?.url.startsWith(origin + '/');
  contents.ipc.handle(targetChannel, event => isAppFrame(event) ? controlsTarget : null);
  contents.ipc.on(controlsChannel, (event, action) => {
    if (!isAppFrame(event)) return;
    if (action === 'minimize') window.minimize();
    if (action === 'close') window.close();
  });
  contents.once('destroyed', () => session.unregisterPreloadScript(id));
  return window;
}
