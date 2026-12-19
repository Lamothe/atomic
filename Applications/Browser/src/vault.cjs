const fs = require('node:fs');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { webUrl } = require('./urls.cjs');
const { runJson } = require('./child-json.cjs');

function parseCsv(text) {
  const rows = [];
  let row = [];
  let value = '';
  let quoted = false;
  let closed = false;
  const input = text.replace(/^\uFEFF/, '');
  for (let i = 0; i <= input.length; i++) {
    const char = input[i];
    if (quoted) {
      if (char === '"' && input[i + 1] === '"') {
        value += '"';
        i++;
      } else if (char === '"') {
        quoted = false;
        closed = true;
      } else if (char === undefined) {
        throw new Error('The CSV contains an unterminated quoted field.');
      } else {
        value += char;
      }
    } else if (char === ',' || char === '\n' || char === '\r' || char === undefined) {
      row.push(value);
      value = '';
      closed = false;
      if (char !== ',') {
        if (row.some(field => field !== '')) rows.push(row);
        row = [];
        if (char === '\r' && input[i + 1] === '\n') i++;
      }
    } else if (char === '"' && !value && !closed) {
      quoted = true;
    } else if (closed || char === '"') {
      throw new Error('The CSV contains an invalid quoted field.');
    } else {
      value += char;
    }
  }
  return rows;
}

function googleEntries(csv) {
  const [header = [], ...rows] = parseCsv(csv);
  const columns = header.map(cell => cell.trim().toLowerCase());
  const [urlColumn, userColumn, passwordColumn] = ['url', 'username', 'password'].map(name => columns.indexOf(name));
  if (Math.min(urlColumn, userColumn, passwordColumn) < 0) {
    throw new Error('Choose a Google Password Manager CSV with URL, username, and password columns.');
  }
  const entries = [];
  for (const row of rows) {
    const url = webUrl(row[urlColumn]);
    if (url?.protocol !== 'https:' || !row[passwordColumn]) continue;
    entries.push({ origin: url.origin, username: row[userColumn] || '', password: row[passwordColumn] });
  }
  return { entries, skipped: rows.length - entries.length };
}

class Vault {
  constructor(directory, safeStorage) {
    this.filename = path.join(directory, 'vault.dat');
    this.safeStorage = safeStorage;
    this.syncing = false;
  }

  available() {
    return this.safeStorage.isEncryptionAvailable() &&
      (process.platform !== 'linux' || this.safeStorage.getSelectedStorageBackend() !== 'basic_text');
  }

  read() {
    if (!this.available()) throw new Error('An unlocked system keyring is required to use the password vault.');
    let encrypted;
    try {
      encrypted = fs.readFileSync(this.filename);
    } catch (error) {
      if (error.code === 'ENOENT') return [];
      throw error;
    }
    return JSON.parse(this.safeStorage.decryptString(encrypted)).map(entry => ({ updated: 0, ...entry }));
  }

  accounts(input) {
    const origin = webUrl(input)?.origin;
    if (!origin?.startsWith('https:') || !fs.existsSync(this.filename) || !this.available()) return [];
    return this.read().filter(entry => entry.origin === origin && entry.password !== null).map(entry => entry.username);
  }

  import(filename) {
    this.requireIdle();
    if (!this.available()) throw new Error('An unlocked system keyring is required to import passwords.');
    if (fs.statSync(filename).size > 12 * 1024 * 1024) throw new Error('Choose a CSV smaller than 12 MB.');
    const { entries, skipped } = googleEntries(fs.readFileSync(filename, 'utf8'));
    const key = entry => JSON.stringify([entry.origin, entry.username]);
    const all = new Map(this.read().map(entry => [key(entry), entry]));
    for (const entry of entries) {
      const previous = all.get(key(entry));
      if (!previous || previous.password !== entry.password) {
        all.set(key(entry), { ...entry, updated: this.timestamp(previous) });
      }
    }
    if (entries.length) this.save([...all.values()]);
    return { imported: new Set(entries.map(key)).size, skipped, count: [...all.values()].filter(entry => entry.password !== null).length };
  }

  credential(origin, username) {
    return this.read().find(entry => entry.origin === origin && entry.username === username && entry.password !== null);
  }

  remove(origin, username) {
    this.requireIdle();
    const entries = this.read().map(entry => entry.origin === origin && entry.username === username
      ? { ...entry, updated: this.timestamp(entry), password: null } : entry);
    this.save(entries);
  }

  timestamp(previous) {
    return Math.max(Date.now(), (previous?.updated || 0) + 1);
  }

  requireIdle() {
    if (this.syncing) throw new Error('Wait for the cloud vault sync to finish.');
  }

  save(entries) {
    privateWrite(this.filename, this.safeStorage.encryptString(JSON.stringify(entries)));
  }

  async sync(directory, passphrase) {
    this.requireIdle();
    const core = process.env.ATOMIC_DESKTOP_CORE;
    if (!core) throw new Error('Start ATOMIC through its .NET desktop host to sync passwords.');
    const local = this.read();
    this.syncing = true;
    try {
      const response = await runJson('dotnet', [core, 'cloud-vault'], { directory, passphrase, local },
        { label: 'the encrypted vault service', milliseconds: 45_000, limit: 32 * 1024 * 1024 });
      this.save(response.local);
      return response.local.filter(entry => entry.password !== null).length;
    } finally {
      this.syncing = false;
    }
  }
}

module.exports = { Vault, googleEntries };
