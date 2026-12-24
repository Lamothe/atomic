import { BrowserWindow, app, dialog, ipcMain, protocol, session } from 'electron';
import { projectFiles } from './project-files.mjs';
import { keepAppProfile } from '../../Shared/profile.mjs';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { dirname, join } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const scheme = 'studio';
const origin = 'studio://app';
const root = dirname(dirname(fileURLToPath(import.meta.url)));
keepAppProfile('ATOMIC Studio', 'Audio Studio');
protocol.registerSchemesAsPrivileged([{
  scheme,
  privileges: { standard: true, secure: true, supportFetchAPI: true, corsEnabled: true, stream: true },
}]);

let backend;
let mainWindow;
let quitting = false;

function isStudio(url) {
  return typeof url === 'string' && (url === origin || url.startsWith(origin + '/'));
}

function startBackend(token) {
  backend = spawn('dotnet', [join(root, 'backend/bin/Release/net10.0/Atomic.Studio.Backend.dll')], {
    env: {
      ...process.env,
      ATOMIC_STUDIO_TOKEN: token,
      ATOMIC_STUDIO_STATE: join(app.getPath('userData'), 'library'),
      ATOMIC_STUDIO_RENDERER: join(root, 'dist'),
    },
    cwd: root,
    stdio: ['pipe', 'pipe', 'pipe'],
    windowsHide: true,
  });
  backend.stdin.on('error', () => {});
  backend.stderr.pipe(process.stderr);
  const lines = createInterface({ input: backend.stdout });

  return new Promise((resolve, reject) => {
    let ready = false;
    const timer = setTimeout(() => reject(new Error('The .NET backend did not start in time.')), 15_000);
    backend.on('error', error => {
      clearTimeout(timer);
      reject(error);
    });
    backend.on('exit', (code, signal) => {
      clearTimeout(timer);
      const failure = new Error(`The .NET backend exited (${signal ?? code}).`);
      if (!ready) reject(failure);
      else if (!quitting) dialog.showErrorBox('ATOMIC Studio storage unavailable', failure.message + ' Restart ATOMIC Studio to reconnect.');
    });
    lines.on('line', line => {
      const match = /^ATOMIC_STUDIO_READY (http:\/\/127\.0\.0\.1:\d+)$/.exec(line);
      if (!match) {
        console.log(line);
        return;
      }
      clearTimeout(timer);
      ready = true;
      resolve(match[1]);
    });
  });
}

function createWindow() {
  const window = new BrowserWindow({
    title: app.getName(),
    width: 1440,
    height: 900,
    minWidth: 780,
    minHeight: 580,
    backgroundColor: '#121212',
    autoHideMenuBar: true,
    webPreferences: {
      preload: join(root, 'desktop/preload.cjs'),
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
      backgroundThrottling: false,
    },
  });
  window.removeMenu();
  mainWindow = window;
  let closePending = false;
  let closeAllowed = false;
  const handleCloseReply = (event, allowed) => {
    if (!closePending || event.sender !== window.webContents || event.senderFrame !== window.webContents.mainFrame) return;
    closePending = false;
    if (allowed === true) {
      closeAllowed = true;
      window.close();
    }
  };

  ipcMain.on('studio:close-reply', handleCloseReply);
  window.on('close', event => {
    if (closeAllowed || window.webContents.isCrashed() || !isStudio(window.webContents.getURL())) return;
    event.preventDefault();
    if (!closePending) {
      closePending = true;
      window.webContents.send('studio:close-request');
    }
  });
  window.on('closed', () => {
    ipcMain.removeListener('studio:close-reply', handleCloseReply);
    mainWindow = undefined;
  });

  window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  window.webContents.on('will-navigate', event => event.preventDefault());
  window.webContents.on('will-frame-navigate', event => event.preventDefault());
  return window.loadURL(origin + '/');
}

async function launch() {
  const token = randomBytes(32).toString('hex');
  const address = await startBackend(token);
  const forwardProjectFile = projectFiles(() => mainWindow, isStudio);

  // Keep a stable origin for drafts while the backend uses an ephemeral port.
  protocol.handle(scheme, async request => {
    if (!isStudio(request.url)) return new Response(null, { status: 403 });
    const url = new URL(request.url);
    const headers = new Headers();
    for (const name of ['content-type', 'range']) {
      const value = request.headers.get(name);
      if (value !== null) headers.set(name, value);
    }
    headers.set('X-Audio-Studio-Token', token);
    if (url.pathname.startsWith('/api/atomic-studio/project-file/')) {
      return forwardProjectFile(url.pathname, request, headers, address);
    }
    try {
      return await fetch(address + url.pathname + url.search, {
        method: request.method,
        headers,
        body: request.body,
        duplex: 'half',
        redirect: 'error',
        signal: request.signal,
      });
    } catch (error) {
      console.error('ATOMIC Studio backend request failed', error);
      return new Response(null, { status: 503 });
    }
  });

  const studioSession = session.defaultSession;
  studioSession.setPermissionCheckHandler((contents, permission, requestingOrigin, details) =>
    contents === mainWindow?.webContents && isStudio(requestingOrigin) &&
    (permission === 'speaker-selection' || (permission === 'media' && details.mediaType === 'audio')));
  studioSession.setPermissionRequestHandler((contents, permission, callback, details) => {
    callback(contents === mainWindow?.webContents && isStudio(details.requestingUrl) &&
      (permission === 'speaker-selection' ||
        (permission === 'media' && details.mediaTypes?.length === 1 && details.mediaTypes[0] === 'audio')));
  });
  studioSession.on('will-download', (event, item, contents) => {
    if (contents !== mainWindow?.webContents || !item.getURL().startsWith('blob:' + origin + '/')) {
      event.preventDefault();
      return;
    }
    item.setSaveDialogOptions({
      title: 'Export WAV',
      defaultPath: join(app.getPath('downloads'), item.getFilename()),
      filters: [{ name: 'WAV audio', extensions: ['wav'] }],
    });
  });
  await createWindow();
}

if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (mainWindow?.isMinimized()) mainWindow.restore();
    mainWindow?.focus();
  });
  app.on('window-all-closed', () => app.quit());
  app.on('will-quit', () => {
    quitting = true;
    backend?.stdin.end();
  });
  app.whenReady().then(launch).catch(error => {
    dialog.showErrorBox('ATOMIC Studio could not start', error.message);
    app.quit();
  });
}
