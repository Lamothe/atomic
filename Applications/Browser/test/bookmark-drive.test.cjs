const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { BookmarkDrive } = require('../src/bookmark-drive.cjs');

const core = path.resolve(__dirname, '../sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop.dll');

test('the native bookmark worker exchanges UTF-8 replicas over the Desktop Drive socket', { skip: process.platform !== 'linux' }, async t => {
  const runtime = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-bd-'));
  const socket = path.join(runtime, 'atomic-drive.sock');
  const name = 'bfe0782d-f891-47e8-869c-8a082b36b0c1.json';
  const folder = 'test-folder';
  const seen = [];
  let contents;
  const server = http.createServer(async (request, response) => {
    const url = new URL(request.url, 'http://atomic-drive');
    seen.push([request.method, url.pathname, url.searchParams.get('folder')]);
    if (url.pathname === '/bookmarks/open') {
      response.setHeader('content-type', 'application/json');
      response.end(JSON.stringify({ folder, replicas: [{ id: 'replica', name, version: '1' }] }));
    } else if (request.method === 'PUT') {
      const chunks = [];
      for await (const chunk of request) chunks.push(chunk);
      contents = Buffer.concat(chunks);
      response.statusCode = 204;
      response.end();
    } else {
      response.statusCode = contents ? 200 : 404;
      response.end(contents);
    }
  });
  const oldRuntime = process.env.XDG_RUNTIME_DIR;
  const oldCore = process.env.ATOMIC_DESKTOP_CORE;
  t.after(async () => {
    if (oldRuntime === undefined) delete process.env.XDG_RUNTIME_DIR;
    else process.env.XDG_RUNTIME_DIR = oldRuntime;
    if (oldCore === undefined) delete process.env.ATOMIC_DESKTOP_CORE;
    else process.env.ATOMIC_DESKTOP_CORE = oldCore;
    await new Promise(resolve => server.close(resolve));
    await fs.rm(runtime, { recursive: true, force: true });
  });
  await new Promise((resolve, reject) => server.once('error', reject).listen(socket, resolve));
  process.env.XDG_RUNTIME_DIR = runtime;
  process.env.ATOMIC_DESKTOP_CORE = core;
  const storage = await new BookmarkDrive().open();
  assert.deepEqual(storage.replicas, [name]);
  assert.equal(await storage.read(name), undefined);
  const replica = JSON.stringify({ title: 'São Paulo 🌏' });
  await storage.write(name, replica);
  assert.equal(await storage.read(name), replica);
  assert.deepEqual(seen, [
    ['POST', '/bookmarks/open', null], ['GET', `/bookmarks/${name}`, folder],
    ['PUT', `/bookmarks/${name}`, folder], ['GET', `/bookmarks/${name}`, folder]
  ]);
});
