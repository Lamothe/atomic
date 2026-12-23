import { BrowserWindow, app, dialog, ipcMain, Menu, Notification, protocol, session, shell } from 'electron';
import { keepAppProfile } from '../../Shared/profile.mjs';
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { isAbsolute } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';
import { sourcesFromArgs } from './sources.mjs';
import { terminalLog } from './diagnostics.mjs';
import { migrateProfile, profileName } from './profile.mjs';

const scheme = 'atomic-downloader';
const origin = `${scheme}://app`;
const root = fileURLToPath(new URL('../', import.meta.url));
const chromeBackground = '#14111d';
let pendingSources = sourcesFromArgs(process.argv);
let rendererReady = false;
let backend;
let window;
let quitting = false;
let backendShutdown;
const quitRequested = app.commandLine.hasSwitch('quit');

try {
  if (!app.commandLine.hasSwitch('user-data-dir')) {
    const appData = app.getPath('appData');
    if (!quitRequested) migrateProfile(appData);
    // Quit must not create an empty profile ahead of the first real launch.
    else if (!existsSync(join(appData, profileName))) app.exit(0);
  }
  keepAppProfile(profileName);
} catch (error) {
  dialog.showErrorBox('ATOMIC Downloader could not open its profile', error.message);
  app.exit(1);
}
for (const stream of [process.stdout, process.stderr]) {
  if (stream.isTTY) stream.on('error', () => {});
}
protocol.registerSchemesAsPrivileged([{
  scheme,
  privileges: { standard: true, secure: true, supportFetchAPI: true, corsEnabled: true, stream: true },
}]);

function startBackend(token) {
  backend = spawn('dotnet', [join(root, 'backend/bin/Release/net10.0/Atomic.Downloader.Backend.dll')], {
    cwd: root,
    env: {
      ...process.env,
      ATOMIC_DOWNLOADER_TOKEN: token,
      ATOMIC_DOWNLOADER_STATE: process.env.ATOMIC_DOWNLOADER_STATE ?? join(app.getPath('userData'), 'library'),
      ATOMIC_DOWNLOADER_RENDERER: join(root, 'dist'),
    },
    stdio: ['pipe', 'pipe', process.stderr.isTTY ? 'inherit' : 'ignore'],
    windowsHide: true,
  });
  backend.stdin.on('error', () => {});

  return new Promise((resolve, reject) => {
    let ready = false;
    const timeout = setTimeout(() => reject(new Error('The .NET backend did not start within 15 seconds.')), 15_000);
    backend.on('error', error => {
      clearTimeout(timeout);
      reject(error);
    });
    backend.on('exit', (code, signal) => {
      clearTimeout(timeout);
      const error = new Error(`The .NET backend exited (${signal ?? code}).`);
      if (!ready) reject(error);
      else if (!quitting) {
        void showError('ATOMIC Downloader backend stopped', `${error.message} Restart ATOMIC Downloader to continue transferring.`)
          .finally(() => app.quit());
      }
    });
    createInterface({ input: backend.stdout }).on('line', line => {
      const completionPrefix = 'ATOMIC_DOWNLOADER_COMPLETED ';
      if (line.startsWith(completionPrefix)) {
        if (!quitting && Notification.isSupported()) {
          try {
            new Notification({
              title: 'Download complete',
              body: JSON.parse(line.slice(completionPrefix.length)),
              icon: join(root, 'desktop/atomic-downloader.png'),
            }).show();
          } catch (error) {
            terminalLog(process.stderr, `Could not show download completion notification: ${error.message}`);
          }
        }
        return;
      }
      const match = /^ATOMIC_DOWNLOADER_READY (http:\/\/127\.0\.0\.1:\d+)$/.exec(line);
      if (!match) {
        terminalLog(process.stdout, line);
        return;
      }
      clearTimeout(timeout);
      ready = true;
      resolve(match[1]);
    });
  });
}

function installNativeBridge() {
  ipcMain.handle('atomic-downloader:transfer-menu', (event, action, x, y) => {
    if (event.sender !== window?.webContents) return null;
    return new Promise(resolve => {
      const menu = Menu.buildFromTemplate([
        action === 'start'
          ? { label: 'Start', click: () => resolve('start') }
          : { label: 'Stop', enabled: action === 'stop', click: () => resolve('stop') },
        { type: 'separator' },
        { label: 'Delete…', click: () => resolve('delete') },
      ]);
      menu.popup({
        window,
        x: Math.round(x),
        y: Math.round(y),
        callback: () => resolve(null),
      });
    });
  });
  ipcMain.handle('atomic-downloader:renderer-ready', () => {
    rendererReady = true;
    const sources = pendingSources;
    pendingSources = [];
    return sources;
  });
  ipcMain.handle('atomic-downloader:pick-torrents', async () => {
    const result = await dialog.showOpenDialog(window, {
      title: 'Add torrents',
      filters: [{ name: 'Torrent files', extensions: ['torrent'] }],
      properties: ['openFile', 'multiSelections'],
    });
    return result.canceled ? [] : result.filePaths;
  });
  ipcMain.handle('atomic-downloader:pick-download-folder', async (_event, defaultPath) => {
    const result = await dialog.showOpenDialog(window, {
      title: 'Choose download folder',
      defaultPath: typeof defaultPath === 'string' && isAbsolute(defaultPath) ? defaultPath : undefined,
      properties: ['openDirectory', 'createDirectory'],
    });
    return result.canceled ? null : result.filePaths[0] ?? null;
  });

  ipcMain.handle('atomic-downloader:open-path', async (_event, path) => {
    if (typeof path !== 'string' || !isAbsolute(path) || !existsSync(path)) return 'That file or folder is no longer available.';
    return shell.openPath(path);
  });
}

function deliverSources(sources) {
  if (!sources.length) return;
  if (rendererReady && window && !window.isDestroyed()) {
    window.webContents.send('atomic-downloader:add-sources', sources);
    if (window.isMinimized()) window.restore();
    window.focus();
  } else pendingSources.push(...sources);
}

async function createWindow() {
  window = new BrowserWindow({
    title: app.getName(),
    icon: join(root, 'desktop/atomic-downloader.png'),
    width: 1440,
    height: 900,
    minWidth: 760,
    minHeight: 560,
    backgroundColor: chromeBackground,
    autoHideMenuBar: true,
    webPreferences: {
      preload: join(root, 'desktop/preload.cjs'),
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
    },
  });
  window.removeMenu();
  window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  window.webContents.on('will-navigate', event => event.preventDefault());
  window.webContents.on('will-frame-navigate', event => event.preventDefault());
  window.on('closed', () => { window = undefined; rendererReady = false; });
  await window.loadURL(origin + '/');
}

async function launch() {
  const token = randomBytes(32).toString('hex');
  const address = await startBackend(token);
  if (quitting) return;

  protocol.handle(scheme, async request => {
    if (!isAppUrl(request.url)) return new Response(null, { status: 403 });
    const url = new URL(request.url);
    const headers = new Headers({ 'X-Atomic-Downloader-Token': token });
    for (const name of ['content-type', 'range', 'if-none-match', 'if-modified-since']) {
      const value = request.headers.get(name);
      if (value !== null) headers.set(name, value);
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
      if (!request.signal.aborted) terminalLog(process.stderr, `ATOMIC Downloader backend request failed: ${error.message}`);
      return new Response(null, { status: 503 });
    }
  });

  session.defaultSession.setPermissionCheckHandler(() => false);
  session.defaultSession.setPermissionRequestHandler((_contents, _permission, callback) => callback(false));
  session.defaultSession.on('will-download', event => event.preventDefault());

  installNativeBridge();
  await createWindow();
}

function isAppUrl(url) {
  return typeof url === 'string' && (url === origin || url.startsWith(origin + '/'));
}

async function showError(title, message) {
  // A synchronous error dialog can block delivery of the taskbar Quit request.
  try { await dialog.showMessageBox({ type: 'error', title, message }); }
  catch (error) { terminalLog(process.stderr, `${title}: ${error.message}`); }
}

if (!app.requestSingleInstanceLock({ quitRequested }) || quitRequested) {
  app.quit();
} else {
  app.on('second-instance', (_event, argv, _directory, data) => {
    if (quitting) return;
    if (data?.quitRequested === true) return app.quit();
    const sources = sourcesFromArgs(argv);
    if (sources.length) deliverSources(sources);
    else {
      if (window?.isMinimized()) window.restore();
      window?.focus();
    }
  });
  app.on('open-url', (event, url) => {
    event.preventDefault();
    deliverSources(sourcesFromArgs([url]));
  });
  app.on('open-file', (event, path) => {
    event.preventDefault();
    deliverSources(sourcesFromArgs([path]));
  });
  app.on('window-all-closed', () => app.quit());
  app.on('before-quit', () => { quitting = true; });
  app.on('will-quit', event => {
    if (!backend?.pid || backend.exitCode !== null || backend.signalCode !== null) return;
    event.preventDefault();
    if (backendShutdown) return;
    // EOF asks the engine to stop and save. Keep the singleton until it has exited.
    backendShutdown = once(backend, 'exit');
    backend.stdin.end();
    void backendShutdown.then(() => app.quit());
  });
  app.whenReady().then(() => { if (!quitting) return launch(); }).catch(async error => {
    if (quitting) return;
    await showError('ATOMIC Downloader could not start', error.message);
    app.quit();
  });
}
