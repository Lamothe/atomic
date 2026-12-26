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
  const safeStorage = {
    isEncryptionAvailable: () => true,
    getSelectedStorageBackend: () => 'gnome_libsecret',
    encryptString: value => Buffer.from(value),
    decryptString: buffer => buffer.toString(),
  };
  try {
    const vault = new Vault(profile, safeStorage);
    assert.equal(await vault.loadFromBroker(), true);
    assert.equal(vault.credential('https://example.org', 'alice').password, 'broker-password');

    vault.save([{ origin: 'https://example.org', username: 'alice', password: 'changed-password', updated: 99 }]);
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
