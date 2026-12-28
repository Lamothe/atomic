const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { runJson } = require('./child-json.cjs');

function useStorage(safeStorage, { operation, value }) {
  const secureBackend = process.platform !== 'linux' || ['gnome_libsecret', 'kwallet', 'kwallet5', 'kwallet6']
    .includes(safeStorage.getSelectedStorageBackend());
  const available = secureBackend && safeStorage.isEncryptionAvailable();
  if (operation === 'available') return { available };
  if (!available) throw new Error('An unlocked system keyring is required to use the password vault.');
  if (operation === 'encrypt') return { value: safeStorage.encryptString(value).toString('base64') };
  if (operation === 'decrypt') return { value: safeStorage.decryptString(Buffer.from(value, 'base64')) };
  throw new Error('Unknown vault keyring operation.');
}

function createKeyring(app, safeStorage) {
  const perform = async (operation, value) => {
    const request = { operation, value };
    if (process.platform !== 'linux') return useStorage(safeStorage, request);

    // The protected Linux backend can wait synchronously for a keyring prompt.
    // Electron's async API can select an unprotected fallback, so keep using
    // the protected backend, but in a separate, time-limited Electron process.
    const profile = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-keyring-'));
    try {
      const flags = ['--disable-background-networking', `--user-data-dir=${profile}`];
      for (const name of ['password-store', 'ozone-platform']) {
        if (app.commandLine.hasSwitch(name)) flags.push(`--${name}=${app.commandLine.getSwitchValue(name)}`);
      }
      return await runJson(process.execPath, [...flags, path.join(__dirname, 'keyring-worker.cjs')], request,
        { label: 'The system keyring', milliseconds: 30_000, limit: 64 * 1024 * 1024 });
    } finally {
      await fs.rm(profile, { recursive: true, force: true }).catch(() => {});
    }
  };

  // Keep concurrent vault callers from opening multiple unlock prompts.
  let pending = Promise.resolve();
  function run(operation, value) {
    const result = pending.then(() => perform(operation, value));
    pending = result.then(() => {}, () => {});
    return result;
  }

  return {
    available: async () => (await run('available')).available,
    encrypt: async text => Buffer.from((await run('encrypt', text)).value, 'base64'),
    decrypt: async bytes => (await run('decrypt', bytes.toString('base64'))).value,
  };
}

module.exports = { createKeyring, useStorage };
