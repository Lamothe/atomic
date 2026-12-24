import { app, dialog, ipcMain } from 'electron';
import { randomUUID } from 'node:crypto';
import { readFile, rename, rm, stat, writeFile } from 'node:fs/promises';
import { basename, dirname, extname, isAbsolute, join } from 'node:path';

const extension = '.atomicstudio';
const filters = [{ name: 'ATOMIC Studio projects', extensions: [extension.slice(1)] }];
const route = /^\/api\/atomic-studio\/project-file\/([\da-f-]{36})(\/assets\/[\da-f-]{36})?$/i;
const isProjectPath = path => typeof path === 'string' && isAbsolute(path) && extname(path).toLowerCase() === extension;
const name = path => basename(path, extname(path));
const describe = (id, file) => ({ id, name: name(file.path) });
const failure = (status, message) => Response.json({ message }, { status });

async function version(path) {
  try {
    const info = await stat(path, { bigint: true });
    if (!info.isFile()) throw new Error('The selected path is not a file.');
    return `${info.dev}:${info.ino}:${info.size}:${info.mtimeNs}:${info.ctimeNs}`;
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  }
}

export function projectFiles(getWindow, isStudio) {
  const files = new Map();
  let active;
  let pickerOpen = false;
  const receipt = () => join(app.getPath('userData'), 'project-file.json');
  function handle(channel, command) {
    ipcMain.handle(channel, (event, ...args) => {
      const window = getWindow();
      if (!window || event.sender !== window.webContents || event.senderFrame !== window.webContents.mainFrame || !isStudio(event.senderFrame?.url)) {
        throw new Error('No Studio window is available.');
      }
      return command(window, ...args);
    });
  }

  handle('studio:pick-project-file', async (window, mode, suggestion) => {
    if (pickerOpen) return null;
    if (mode !== 'open' && mode !== 'save') throw new Error('Unsupported project action.');
    pickerOpen = true;
    try {
      // The current file and the native picker are the only sources of filesystem paths.
      const previous = files.get(active)?.path;
      const folder = previous ? dirname(previous) : app.getPath('documents');
      let path;
      if (mode === 'open') {
        const chosen = await dialog.showOpenDialog(window, { title: 'Open Studio project', defaultPath: folder, filters, properties: ['openFile'] });
        if (chosen.canceled) return null;
        [path] = chosen.filePaths;
      } else {
        const baseName = typeof suggestion === 'string' ? suggestion.slice(0, 120).replace(/[<>:"/\\|?*\x00-\x1f]/g, '_').trim() : '';
        const chosen = await dialog.showSaveDialog(window, {
          title: 'Save Studio project',
          defaultPath: join(folder, `${baseName || 'Untitled backing track'}${extension}`),
          filters,
          properties: ['createDirectory', 'showOverwriteConfirmation'],
        });
        if (chosen.canceled) return null;
        path = chosen.filePath;
        if (path && !path.toLowerCase().endsWith(extension)) {
          path += extension;
          if (await version(path) !== null) throw new Error(`“${basename(path)}” already exists. Choose the full filename to replace it.`);
        }
      }
      if (!isProjectPath(path)) throw new Error(`Choose an ${extension} project file.`);
      const file = { path, version: await version(path) };
      const id = randomUUID();
      for (const key of files.keys()) if (key !== active) files.delete(key);
      files.set(id, file);
      return describe(id, file);
    } finally { pickerOpen = false; }
  });

  handle('studio:remember-project-file', async (_window, id) => {
    if (id === null) {
      active = undefined;
      files.clear();
      await rm(receipt(), { force: true });
      return;
    }
    const file = files.get(id);
    if (!file) throw new Error('Choose the project file again.');
    active = id;
    for (const key of files.keys()) if (key !== id) files.delete(key);
    const temp = `${receipt()}.${randomUUID()}.tmp`;
    try {
      await writeFile(temp, JSON.stringify({ id, ...file }), { flag: 'wx', mode: 0o600 });
      await rename(temp, receipt());
    } finally { await rm(temp, { force: true }); }
  });

  handle('studio:restore-project-file', async (_window, id) => {
    try {
      const saved = JSON.parse(await readFile(receipt(), 'utf8'));
      if (typeof id !== 'string' || saved.id !== id || !isProjectPath(saved.path) || typeof saved.version !== 'string') return null;
      files.set(id, { path: saved.path, version: saved.version });
      active = id;
      return describe(id, saved);
    } catch (error) {
      if (error.code === 'ENOENT' || error instanceof SyntaxError) return null;
      throw error;
    }
  });

  return async (pathname, request, headers, address) => {
    const match = route.exec(pathname);
    const file = match && files.get(match[1]);
    if (!file) return failure(404, 'Choose the project file again.');
    try {
      if (await version(file.path) !== file.version) {
        return failure(409, 'The project file has changed on disk. Use Save As to keep your edits, or reopen the file.');
      }
      headers.set('X-Audio-Studio-Project-Path', Buffer.from(file.path, 'utf8').toString('base64'));
      const result = await fetch(address + '/studio-file' + (match[2] ?? ''), {
        method: request.method, headers, body: request.body, duplex: 'half', redirect: 'error', signal: request.signal,
      });
      if (result.ok && request.method === 'PUT') file.version = await version(file.path);
      return result;
    } catch (error) {
      console.error('ATOMIC Studio could not access the selected project', error);
      return failure(503, 'The selected file could not be read or written. Check permissions and available disk space.');
    }
  };
}
