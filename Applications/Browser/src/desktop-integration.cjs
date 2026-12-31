const path = require('node:path');
const { runJson } = require('./child-json.cjs');

function desktopAvailable(env = process.env, platform = process.platform) {
  return platform === 'linux' && Boolean(env.ATOMIC_DESKTOP_CORE) &&
    (env.XDG_CURRENT_DESKTOP || '').split(':').some(name => name.toUpperCase() === 'ATOMIC');
}

class DesktopIntegration {
  constructor(preferences, available = desktopAvailable()) {
    this.preferences = preferences;
    this.available = available;
    // Keep the mode fixed for the process so a switch cannot interrupt a remote write.
    this.active = available && this.requested;
  }

  get requested() { return this.preferences.data.desktopIntegration === true; }

  state() {
    return { available: this.available, requested: this.requested, active: this.active,
      restart: this.available && this.active !== this.requested };
  }

  set(enabled) {
    if (typeof enabled !== 'boolean' || (enabled && !this.available)) {
      throw new Error('Open Browser from ATOMIC Desktop to enable integration.');
    }
    this.preferences.set('desktopIntegration', enabled);
  }
}

function driveRequest(command, request, limit, milliseconds) {
  const core = process.env.ATOMIC_DESKTOP_CORE;
  if (!core || process.platform !== 'linux') throw new Error('Open Browser from ATOMIC Desktop to use Google Drive.');
  // Use the native apphost: the service checks the peer executable.
  return runJson(path.join(path.dirname(core), 'Atomic.Desktop'), [command], request, {
    label: 'the Desktop Drive service', limit, milliseconds
  });
}

class BrowserDrive {
  constructor(request = data => driveRequest('browser-drive', data, 48 * 1024 * 1024, 42_000)) {
    this.request = request;
  }

  async readRules(folder) {
    const { contents, ...snapshot } = await this.request({ operation: 'read-rules', folder });
    return { ...snapshot, contents: contents === null ? null : Buffer.from(contents, 'base64').toString('utf8') };
  }

  writeRules({ folder, revision }, contents) {
    return this.request({ operation: 'write-rules', folder, revision, contents: Buffer.from(contents).toString('base64') });
  }

  vaultState() {
    return this.request({ operation: 'vault-state' });
  }

  setVaultPassphrase(passphrase) {
    return this.request({ operation: 'vault-passphrase', passphrase });
  }

  exchangePasswords(local) {
    return this.request({ operation: 'exchange-passwords', local });
  }
}

module.exports = { BrowserDrive, DesktopIntegration, driveRequest };
