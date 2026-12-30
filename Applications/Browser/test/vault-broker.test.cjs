const assert = require('node:assert/strict');
const fs = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { Vault } = require('../src/vault.cjs');

test('Browser loads logins from the Desktop broker and writes changes back', async () => {
  const runtime = fs.mkdtempSync(path.join(os.tmpdir(), 'atomic-broker-'));
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'atomic-profile-'));
  process.env.XDG_RUNTIME_DIR = runtime;
  const socketPath = path.join(runtime, 'atomic-vault.sock');
  const puts = [];
  let secret = 'broker-password';
  const entry = { id: 'login\u001fhttps://example.org\u001falice', kind: 'login', origin: 'https://example.org', username: 'alice', allowedApps: ['atomic-browser'], updated: 10 };
  const server = net.createServer(socket => {
    let buffer = '';
    socket.on('data', chunk => {
      buffer += chunk;
      const newline = buffer.indexOf('\n');
      if (newline < 0) return;
      const request = JSON.parse(buffer.slice(0, newline));
      let response;
      if (request.op === 'register') response = { ok: true };
      else if (request.op === 'list') response = { ok: true, entries: [entry] };
      else if (request.op === 'get') response = { ok: true, value: secret };
      else if (request.op === 'put') { puts.push(request.entry); secret = request.entry.password; response = { ok: true }; }
      else response = { ok: false, error: 'unknown' };
      socket.end(JSON.stringify(response) + '\n');
    });
  });
  await new Promise(resolve => server.listen(socketPath, resolve));
  const keyring = {
    available: async () => true,
    encrypt: async value => Buffer.from(value),
    decrypt: async buffer => buffer.toString(),
  };
  try {
    const vault = new Vault(profile, keyring);
    const local = { origin: 'https://local.example.org', username: 'offline', password: 'local-only-fixture', updated: 7 };
    await vault.saveLocal([local]);
    assert.equal(await vault.loadFromBroker(), true);
    assert.deepEqual(await vault.credential(local.origin, local.username), local);
    assert.equal((await vault.credential('https://example.org', 'alice')).password, 'broker-password');

    await vault.save([{ origin: 'https://example.org', username: 'alice', password: 'changed-password', updated: 99 }]);
    for (let tries = 0; puts.length === 0 && tries < 50; tries++) await new Promise(r => setTimeout(r, 20));
    assert.equal(puts.length, 1);
    assert.equal(puts[0].password, 'changed-password');
    assert.deepEqual(puts[0].allowedApps, ['atomic-browser']);
  } finally {
    await new Promise(resolve => server.close(resolve));
    fs.rmSync(runtime, { recursive: true, force: true });
    fs.rmSync(profile, { recursive: true, force: true });
  }
});

test('integrated vault follows Desktop policy and never sends logins when password sharing is off', async t => {
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'atomic-vault-policy-'));
  t.after(() => fs.rmSync(profile, { recursive: true, force: true }));
  const keyring = { available: async () => true, encrypt: async text => Buffer.from(text), decrypt: async buffer => buffer.toString() };
  const vault = new Vault(profile, keyring);
  const login = { origin: 'https://example.org', username: 'local', password: 'fixture-local', updated: 10 };
  const remote = { ...login, password: 'fixture-remote', updated: 20 };
  await vault.saveLocal([login]);
  await vault.syncDesktop();
  let enabled = false;
  let exchanges = 0;
  vault.desktop = {
    passwordPolicy: async () => ({ enabled }),
    async exchangePasswords(logins) {
      exchanges++;
      assert.deepEqual(logins, [login]);
      // An import or removal can complete while Desktop is syncing.
      await vault.remove(login.origin, login.username);
      return { logins: [remote] };
    }
  };
  await vault.syncDesktop();
  assert.equal(exchanges, 0);
  enabled = true;
  await vault.syncDesktop();
  assert.equal(exchanges, 1);
  assert.equal(await vault.credential(login.origin, login.username), undefined);
  assert.equal((await vault.read())[0].password, null);
});
