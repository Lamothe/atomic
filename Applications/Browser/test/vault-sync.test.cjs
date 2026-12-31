const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { Vault } = require('../src/vault.cjs');

test('Browser does not start a vault exchange until its local passphrase is configured', async t => {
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
    vaultState: async () => ({ configured: enabled }),
    async setVaultPassphrase(passphrase) {
      assert.equal(passphrase, 'test-vault-passphrase');
      enabled = true;
      return { configured: true };
    },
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
  await vault.setVaultPassphrase('test-vault-passphrase');
  // The successful setup triggers a passphrase-free exchange in Browser’s own worker.
  for (let tries = 0; vault.syncing && tries < 50; tries++) await new Promise(resolve => setTimeout(resolve, 10));
  assert.equal(exchanges, 1);
  assert.equal(await vault.credential(login.origin, login.username), undefined);
  assert.equal((await vault.read())[0].password, null);
});
