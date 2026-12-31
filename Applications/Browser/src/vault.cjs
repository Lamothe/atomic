const fs = require('node:fs');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { webUrl } = require('./urls.cjs');

function vaultKey(entry) {
  return JSON.stringify([entry.origin, entry.username]);
}

class Vault {
  constructor(directory, keyring) {
    this.filename = path.join(directory, 'vault.dat');
    this.keyring = keyring;
    this.writing = false;
    this.localRead = null;
    this.desktopStatus = '';
    this.desktopConfigured = null;
  }

  async available() {
    try {
      if ((await this.read()) !== null) return true;
      return await this.keyring.available();
    } catch {
      return false;
    }
  }

  read() {
    return this.localRead ?? this.cacheRead(this.readLocal());
  }

  cacheRead(pending) {
    this.localRead = pending;
    const clear = () => {
      if (this.localRead === pending) this.localRead = null;
    };
    // Share a pending unlock and reuse the result briefly, without keeping
    // decrypted local vault data in memory for the Browser's whole lifetime.
    void pending.then(() => setTimeout(clear, 30_000).unref(), clear);
    return pending;
  }

  async readLocal() {
    let encrypted;
    try {
      encrypted = await fs.promises.readFile(this.filename);
    } catch (error) {
      if (error.code === 'ENOENT') return null;
      throw error;
    }
    return JSON.parse(await this.keyring.decrypt(encrypted)).map(entry => ({ updated: 0, ...entry }));
  }

  async accounts(input) {
    const origin = webUrl(input)?.origin;
    if (!origin?.startsWith('https:')) return [];
    return ((await this.read()) ?? []).filter(entry => entry.origin === origin && entry.password !== null).map(entry => entry.username);
  }

  async credential(origin, username) {
    return (await this.read())?.find(entry => entry.origin === origin && entry.username === username && entry.password !== null);
  }

  remove(origin, username) {
    return this.mutate(async () => {
      const entries = ((await this.read()) ?? []).map(entry => entry.origin === origin && entry.username === username
        ? { ...entry, updated: this.timestamp(entry), password: null } : entry);
      await this.saveLocal(entries);
    });
  }

  timestamp(previous) {
    return Math.max(Date.now(), (previous?.updated || 0) + 1);
  }

  async mutate(action) {
    if (this.writing) throw new Error('Wait for the current vault operation to finish.');
    this.writing = true;
    try {
      return await action();
    } finally {
      this.writing = false;
    }
  }

  async saveLocal(entries) {
    privateWrite(this.filename, await this.keyring.encrypt(JSON.stringify(entries)));
    this.cacheRead(Promise.resolve(entries));
  }

  startDesktop(drive, onChange) {
    this.desktop = drive;
    this.onDesktopChange = onChange;
    this.timer = setInterval(() => void this.syncDesktop(), 30_000);
    this.timer.unref();
    void this.syncDesktop();
  }

  stopDesktop() { clearInterval(this.timer); }

  setDesktopState(configured, status = '') {
    if (this.desktopStatus === status && this.desktopConfigured === configured) return;
    this.desktopStatus = status;
    this.desktopConfigured = configured;
    this.onDesktopChange?.();
  }

  async setVaultPassphrase(passphrase) {
    if (!this.desktop) throw new Error('Enable ATOMIC Desktop integration to share Browser passwords.');
    if (this.syncing) throw new Error('Wait for the current Browser vault sync to finish, then try again.');
    this.syncing = true;
    try {
      const { configured } = await this.desktop.setVaultPassphrase(passphrase);
      this.setDesktopState(configured);
    } finally {
      this.syncing = false;
    }
    void this.syncDesktop();
  }

  async syncDesktop() {
    if (!this.desktop || this.syncing || this.writing) return;
    this.syncing = true;
    try {
      const configured = this.desktopConfigured ?? (await this.desktop.vaultState()).configured;
      if (!configured) {
        this.setDesktopState(false);
        return;
      }
      this.setDesktopState(true, this.desktopStatus);
      const { logins } = await this.desktop.exchangePasswords((await this.read()) ?? []);
      if (logins && !this.writing) {
        await this.mutate(async () => {
          const current = (await this.read()) ?? [];
          // A local removal may have completed while Browser was syncing.
          const merged = mergeLogins(current, logins);
          if (JSON.stringify(merged) !== JSON.stringify(current)) await this.saveLocal(merged);
        });
      }
      this.setDesktopState(logins !== null);
    } catch (error) {
      this.setDesktopState(this.desktopConfigured, 'Passwords: ' + error.message);
    } finally {
      this.syncing = false;
    }
  }
}

function mergeLogins(local, remote) {
  const entries = new Map(local.map(entry => [vaultKey(entry), entry]));
  for (const entry of remote) {
    const key = vaultKey(entry);
    const previous = entries.get(key);
    if (!previous || entry.updated > previous.updated ||
        (entry.updated === previous.updated && (entry.password === null ||
          previous.password !== null && entry.password > previous.password))) entries.set(key, entry);
  }
  return [...entries.values()];
}

module.exports = { Vault };
