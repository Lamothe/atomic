const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { BrowserDrive, DesktopIntegration } = require('../src/desktop-integration.cjs');

const core = path.resolve(__dirname, '../sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop.dll');

test('Desktop integration is opt-in, only active after reopening, and unavailable on another desktop', () => {
  const preferences = { data: {}, set(name, value) { this.data[name] = value; } };
  const current = new DesktopIntegration(preferences, true);
  assert.deepEqual(current.state(), { available: true, active: false, requested: false, restart: false });
  current.set(true);
  assert.deepEqual(current.state(), { available: true, active: false, requested: true, restart: true });
  const reopened = new DesktopIntegration(preferences, true);
  assert.equal(reopened.active, true);
  const standalone = new DesktopIntegration(preferences, false);
  assert.deepEqual(standalone.state(), { available: false, active: false, requested: true, restart: false });
  assert.throws(() => standalone.set(true), /Open Browser from ATOMIC Desktop/);
  standalone.set(false);
  assert.equal(new DesktopIntegration(preferences, true).active, false);
});

test('native Browser worker passes rules and logins to Desktop without a vault passphrase', { skip: process.platform !== 'linux' }, async t => {
  const runtime = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-browser-drive-'));
  const socket = path.join(runtime, 'atomic-drive.sock');
  const previous = { XDG_RUNTIME_DIR: process.env.XDG_RUNTIME_DIR, ATOMIC_DESKTOP_CORE: process.env.ATOMIC_DESKTOP_CORE };
  Object.assign(process.env, { XDG_RUNTIME_DIR: runtime, ATOMIC_DESKTOP_CORE: core });
  const folder = 'test-browser-folder';
  const files = new Map();
  let writes = 0;
  const server = http.createServer(async (request, response) => {
    const url = new URL(request.url, 'http://atomic-drive');
    if (url.pathname === '/browser-sync/password-policy') {
      response.setHeader('Content-Type', 'application/json');
      response.end(JSON.stringify({ enabled: true }));
      return;
    }
    if (url.pathname === '/browser-sync/logins') {
      assert.equal(request.method, 'POST');
      const chunks = [];
      for await (const chunk of request) chunks.push(chunk);
      const logins = JSON.parse(Buffer.concat(chunks));
      assert.ok(Array.isArray(logins));
      assert.equal(logins[0].username, 'fixture-login');
      assert.equal(url.search, '');
      response.setHeader('Content-Type', 'application/json');
      response.end(JSON.stringify({ logins }));
      return;
    }
    assert.equal(url.pathname, '/browser-sync/rules');
    const file = files.get(url.pathname);
    response.setHeader('X-Atomic-Folder', folder);
    if (request.method === 'PUT') {
      assert.equal(url.searchParams.get('folder'), folder);
      assert.equal(url.searchParams.get('revision'), file?.revision ?? null);
      const chunks = [];
      for await (const chunk of request) chunks.push(chunk);
      const revision = `test:${++writes}`;
      files.set(url.pathname, { contents: Buffer.concat(chunks), revision });
      response.setHeader('X-Atomic-Revision', revision);
      response.writeHead(204).end();
    } else if (file) {
      response.setHeader('X-Atomic-Revision', file.revision);
      response.end(file.contents);
    } else {
      response.writeHead(404).end();
    }
  });
  t.after(async () => {
    for (const [key, value] of Object.entries(previous)) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
    await new Promise(resolve => server.close(resolve));
    await fs.rm(runtime, { recursive: true, force: true });
  });
  await new Promise((resolve, reject) => server.once('error', reject).listen(socket, resolve));
  const drive = new BrowserDrive();
  const snapshot = await drive.readRules();
  assert.deepEqual(snapshot, { folder, revision: null, contents: null });
  const rules = JSON.stringify({ version: 1, rules: [], sample: 'Māori 🌏' });
  await drive.writeRules(snapshot, rules);
  assert.equal((await drive.readRules(folder)).contents, rules);

  const login = { origin: 'https://example.org', username: 'fixture-login', password: 'fixture-secret', updated: 10 };
  assert.deepEqual(await drive.passwordPolicy(), { enabled: true });
  assert.deepEqual(await drive.exchangePasswords([login]), { logins: [login] });
  assert.equal(writes, 1);
});
