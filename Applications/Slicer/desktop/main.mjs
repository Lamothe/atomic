import { app, dialog, ipcMain, net, protocol, session } from 'electron';
import { basename, join, resolve, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createAppWindow } from '../../Shared/WindowChrome/window.mjs';
import { slicePlate } from './slice.mjs';

const scheme = 'atomic-slicer';
const origin = `${scheme}://app`;
const root = fileURLToPath(new URL('../', import.meta.url));
const dist = join(root, 'dist');
let window;
let activeExport;

app.setName('ATOMIC Slicer');
protocol.registerSchemesAsPrivileged([{
  scheme,
  privileges: { standard: true, secure: true, supportFetchAPI: true },
}]);

function checkSender(event) {
  const frame = event.senderFrame;
  if (!window || !frame || frame !== window.webContents.mainFrame || frame.url !== origin + '/') {
    throw new Error('This action is available only from the build plate.');
  }
}

function installBridge() {
  ipcMain.handle('slicer:export', async (event, request) => {
    checkSender(event);
    if (activeExport) return { error: 'An export is already in progress.' };
    const controller = new AbortController();
    activeExport = controller;
    try {
      const filename = basename(String(request.name)).replace(/[^a-z0-9 _-]/gi, '_').trim().slice(0, 80) || 'plate';
      const choice = await dialog.showSaveDialog(window, {
        title: 'Export G-code',
        defaultPath: join(app.getPath('documents'), filename + '.gcode'),
        filters: [{ name: 'Marlin G-code', extensions: ['gcode'] }],
      });
      if (choice.canceled || !choice.filePath) return { cancelled: true };
      if (!/\.gcode$/i.test(choice.filePath)) return { error: 'Save the file with a .gcode extension.' };
      const output = choice.filePath;
      const result = await slicePlate({
        meshes: request.meshes,
        settings: request.settings,
        output,
        signal: controller.signal,
        onStage: stage => {
          if (!event.sender.isDestroyed()) event.sender.send('slicer:progress', stage);
        },
      });
      return { filename: basename(output), layers: result.layers };
    } catch (error) {
      if (controller.signal.aborted) return { cancelled: true };
      console.error(error);
      return { error: error.message };
    } finally {
      activeExport = undefined;
    }
  });
  ipcMain.handle('slicer:cancel', event => {
    checkSender(event);
    activeExport?.abort();
  });
}

async function launch() {
  protocol.handle(scheme, request => {
    const url = new URL(request.url);
    if (url.host !== 'app' || request.method !== 'GET') return new Response(null, { status: 403 });
    try {
      const path = resolve(dist, '.' + decodeURIComponent(url.pathname === '/' ? '/index.html' : url.pathname));
      if (!path.startsWith(dist + sep)) return new Response(null, { status: 403 });
      return net.fetch(pathToFileURL(path).href).catch(() => new Response(null, { status: 404 }));
    } catch {
      return new Response(null, { status: 400 });
    }
  });

  session.defaultSession.setPermissionCheckHandler(() => false);
  session.defaultSession.setPermissionRequestHandler((_contents, _permission, callback) => callback(false));

  installBridge();
  window = createAppWindow({
    title: 'ATOMIC Slicer',
    icon: join(root, 'desktop/atomic-slicer.png'),
    width: 1400,
    height: 900,
    minWidth: 830,
    minHeight: 620,
    backgroundColor: '#151a21',
    autoHideMenuBar: true,
    webPreferences: {
      preload: join(root, 'desktop/preload.cjs'),
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
    },
  }, { origin, symbolColor: '#dde6ef' });
  window.removeMenu();
  window.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
  window.webContents.on('will-navigate', event => event.preventDefault());
  window.webContents.on('will-frame-navigate', event => event.preventDefault());
  await window.loadURL(origin + '/');
}

app.on('before-quit', () => activeExport?.abort());
app.on('window-all-closed', () => app.quit());
app.whenReady().then(launch).catch(error => {
  dialog.showErrorBox('ATOMIC Slicer could not start', error.message);
  app.quit();
});
