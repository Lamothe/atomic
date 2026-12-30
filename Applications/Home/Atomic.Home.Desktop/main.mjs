import { BrowserWindow, app, dialog, ipcMain, protocol, session, Tray, Menu } from 'electron';
import { keepAppProfile } from '../../Shared/profile.mjs';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const directory = fileURLToPath(new URL('.', import.meta.url));
const backendPath = join(directory, 'dist', 'backend');
const scheme = 'atomic-home';
const origin = 'atomic-home://editor';

keepAppProfile('ATOMIC Home', 'Smart Home');
protocol.registerSchemesAsPrivileged([{
  scheme,
  privileges: { standard: true, secure: true, supportFetchAPI: true, corsEnabled: true },
}]);

let backend;
let mainWindow;
let tray;
let exiting = false;
let quitting = false;

function startBackend(token) {
  backend = spawn('dotnet', [join(backendPath, 'Atomic.Home.dll'), 'desktop'], {
    cwd: backendPath,
    env: { ...process.env, ATOMIC_HOME_DESKTOP_TOKEN: token },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  backend.stdin.on('error', () => {});
  backend.stderr.pipe(process.stderr);
  const lines = createInterface({ input: backend.stdout });

  return new Promise((resolve, reject) => {
    let started = false;
    const timeout = setTimeout(() => reject(new Error('The ATOMIC Home backend did not report a listening address.')), 15_000);
    backend.on('error', error => {
      clearTimeout(timeout);
      reject(error);
    });
    backend.on('exit', (code, signal) => {
      clearTimeout(timeout);
      const error = new Error(`The ATOMIC Home backend exited (${signal ?? code}).`);
      if (!started) reject(error);
      else if (!quitting) {
        dialog.showErrorBox('ATOMIC Home backend disconnected', error.message);
        app.quit();
      }
    });
    lines.on('line', line => {
      const match = /^ATOMIC_HOME_DESKTOP_READY (http:\/\/127\.0\.0\.1:\d+)$/.exec(line);
      if (!match) {
        console.log(line);
        return;
      }
      started = true;
      clearTimeout(timeout);
      resolve(match[1]);
    });
  });
}

async function launch() {
  const token = randomBytes(32).toString('hex');
  const address = await startBackend(token);
  protocol.handle(scheme, async request => {
    if (!request.url.startsWith(origin + '/') ||
        (request.initiatorOrigin && request.initiatorOrigin !== origin)) {
      return new Response(null, { status: 403 });
    }

    const url = new URL(request.url);
    const headers = new Headers({ 'X-Atomic-Home-Desktop-Token': token });
    for (const name of ['accept', 'content-type']) {
      const value = request.headers.get(name);
      if (value !== null) headers.set(name, value);
    }
    try {
      const response = await fetch(address + url.pathname + url.search, {
        method: request.method,
        body: request.body,
        headers,
        duplex: 'half',
        redirect: 'error',
        cache: 'no-store',
        signal: request.signal,
      });
      const responseHeaders = new Headers(response.headers);
      responseHeaders.set('Cache-Control', 'no-store');
      return new Response(response.body, { status: response.status, statusText: response.statusText, headers: responseHeaders });
    } catch (error) {
      if (!request.signal.aborted) console.error('ATOMIC Home backend request failed', error);
      return new Response(null, { status: 503 });
    }
  });

  session.defaultSession.setPermissionCheckHandler(() => false);
  session.defaultSession.setPermissionRequestHandler((_contents, _permission, callback) => callback(false));

  mainWindow = new BrowserWindow({
    title: app.getName(),
    show: process.env.ATOMIC_START_AT_LOGIN !== '1' && !process.argv.includes('--start-hidden'),
    icon: join(directory, 'atomic-home.png'),
    width: 1240,
    height: 900,
    minWidth: 700,
    minHeight: 560,
    backgroundColor: '#121212',
    webPreferences: {
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
      preload: join(directory, 'window-visibility.cjs'),
    },
  });
  // Chromium can report a hidden window as visible on Linux, including at login.
  const isVisible = () => mainWindow.isVisible() && !mainWindow.isMinimized();
  const visibilityChannel = 'atomic-home:window-visibility';
  ipcMain.handle(visibilityChannel, event => event.sender === mainWindow.webContents && isVisible());
  for (const event of ['show', 'hide', 'restore', 'minimize']) {
    mainWindow.on(event, () => mainWindow.webContents.send(visibilityChannel, event !== 'hide' && event !== 'minimize'));
  }
  tray = new Tray(join(directory, 'atomic-home.png'));
  tray.setToolTip(app.getName());
  tray.setContextMenu(Menu.buildFromTemplate([
    { label: 'Open ATOMIC Home', click: () => mainWindow.show() },
    { label: 'Quit', click: () => { exiting = true; app.quit(); } },
  ]));
  tray.on('click', () => mainWindow.show());
  mainWindow.on('close', event => { if (!exiting) { event.preventDefault(); mainWindow.hide(); } });
  mainWindow.removeMenu();
  mainWindow.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  mainWindow.webContents.on('will-frame-navigate', event => event.preventDefault());
  await mainWindow.loadURL(origin + '/');
}

const startHidden = process.env.ATOMIC_START_AT_LOGIN === '1' || process.argv.includes('--start-hidden');

if (!app.requestSingleInstanceLock({ startHidden })) {
  app.quit();
} else {
  app.on('second-instance', (_event, argv, _workingDirectory, data) => {
    if (argv.includes('--quit')) { exiting = true; app.quit(); return; }
    if (data.startHidden || argv.includes('--start-hidden')) return;
    if (!mainWindow || mainWindow.isDestroyed()) return;
    if (mainWindow.isMinimized()) mainWindow.restore();
    mainWindow.show();
    mainWindow.focus();
  });
  app.on('window-all-closed', () => app.quit());
  app.on('before-quit', event => {
    exiting = true;
    if (!backend?.pid || backend.exitCode !== null || backend.signalCode !== null) return;
    event.preventDefault();
    if (quitting) return;
    quitting = true;
    const exited = once(backend, 'exit');
    backend.stdin.end();
    void exited.then(() => app.quit());
  });
  if (process.argv.includes('--quit')) { exiting = true; app.quit(); }
  else app.whenReady().then(launch).catch(error => {
    dialog.showErrorBox('ATOMIC Home could not start', error.message);
    app.quit();
  });
}
