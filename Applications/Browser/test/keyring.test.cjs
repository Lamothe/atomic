const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { useStorage } = require('../src/keyring.cjs');
const { Vault } = require('../src/vault.cjs');

test('local vault reads share a pending unlock and can retry after failure', async t => {
  const profile = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-keyring-test-'));
  t.after(() => fs.rm(profile, { recursive: true, force: true }));
  const origin = 'https://example.org';
  const entries = [{ origin, username: 'alice', password: 'test-password', updated: 1 }];
  const filename = path.join(profile, 'vault.dat');
  const stored = Buffer.from(JSON.stringify(entries));
  await fs.writeFile(filename, stored, { mode: 0o600 });
  let attempts = 0;
  const unlock = Promise.withResolvers();
  const started = Promise.withResolvers();
  const vault = new Vault(profile, {
    decrypt: async buffer => {
      if (++attempts === 1) {
        started.resolve();
        await unlock.promise;
      }
      return buffer.toString();
    },
    encrypt: async () => { throw Error('keyring locked'); }
  });
  const first = vault.available();
  const second = assert.rejects(vault.accounts(origin), /locked/);
  await started.promise;
  unlock.reject(new Error('keyring locked'));
  assert.equal(await first, false);
  await second;
  assert.equal(attempts, 1);
  assert.deepEqual(await vault.accounts(origin), ['alice']);
  assert.equal(attempts, 2);
  await assert.rejects(vault.remove(origin, 'alice'), /locked/);
  assert.deepEqual(await fs.readFile(filename), stored);
  assert.deepEqual(await vault.accounts(origin), ['alice']);
});

test('Linux keyring never writes with the basic storage backend', { skip: process.platform !== 'linux' }, () => {
  const storage = { getSelectedStorageBackend: () => 'basic_text' };
  assert.deepEqual(useStorage(storage, { operation: 'available' }), { available: false });
  assert.throws(() => useStorage(storage, { operation: 'encrypt', value: 'secret' }), /unlocked system keyring/);
});
