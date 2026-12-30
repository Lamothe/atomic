const fs = require('node:fs');
const net = require('node:net');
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

function vaultKey(entry) {
  return JSON.stringify([entry.origin, entry.username]);
}

class Vault {
  constructor(directory, keyring) {
    this.filename = path.join(directory, 'vault.dat');
    this.keyring = keyring;
    this.writing = false;
    this.localRead = null;
    this.brokerActive = false;
    this.desktopStatus = '';
    this.brokerSnapshot = new Map();
  }

  brokerSocketPath() {
    const runtime = process.env.XDG_RUNTIME_DIR || `/run/user/${process.getuid()}`;
    return path.join(runtime, 'atomic-vault.sock');
  }

  brokerRequest(payload) {
    return new Promise((resolve, reject) => {
      const socketPath = this.brokerSocketPath();
      if (!fs.existsSync(socketPath)) return reject(new Error('no vault broker'));
      const socket = net.connect(socketPath);
      let buffer = '';
      socket.setTimeout(5000, () => socket.destroy(new Error('vault broker timeout')));
      socket.on('connect', () => socket.write(JSON.stringify(payload) + '\n'));
      socket.on('data', chunk => {
        buffer += chunk;
        const newline = buffer.indexOf('\n');
        if (newline < 0) return;
        socket.end();
        try { resolve(JSON.parse(buffer.slice(0, newline))); } catch (error) { reject(error); }
      });
      socket.on('error', reject);
      socket.on('end', () => reject(new Error('vault broker closed without a reply')));
    });
  }

  // Load logins through the Desktop vault broker (unlocked at login by the
  // greeter handover). Falls back to the local store when no broker is running. Returns true when broker entries were
  // loaded into the local store.
  async loadFromBroker() {
    if (this.writing) return false;
    this.writing = true;
    try {
      const registered = await this.brokerRequest({ op: 'register', appId: 'atomic-browser' });
      if (!registered.ok) return false;
      const list = await this.brokerRequest({ op: 'list' });
      if (!list.ok || !Array.isArray(list.entries)) return false;
      const entries = [];
      for (const meta of list.entries) {
        const got = await this.brokerRequest({ op: 'get', entryId: meta.id });
        if (!got.ok) return false;
        entries.push({ origin: meta.origin, username: meta.username, password: got.value, updated: meta.updated || 0 });
      }
      await this.saveLocal(mergeLogins((await this.read()) ?? [], entries));
      this.brokerActive = true;
      this.brokerSnapshot = new Map(entries.map(entry => [vaultKey(entry), entry]));
      return true;
    } catch {
      return false;
    } finally {
      this.writing = false;
    }
  }

  async pushToBroker(entries) {
    for (const entry of entries) {
      const key = vaultKey(entry);
      const previous = this.brokerSnapshot.get(key);
      if (previous && previous.password === entry.password && previous.updated === entry.updated) continue;
      const response = await this.brokerRequest({ op: 'put', entry: {
        id: '', kind: 'login', origin: entry.origin, username: entry.username,
        password: entry.password, updated: entry.updated,
        allowedApps: ['atomic-browser'],
      } });
      if (response.ok) this.brokerSnapshot.set(key, entry);
    }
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

  import(filename) {
    return this.mutate(async () => {
      if ((await fs.promises.stat(filename)).size > 12 * 1024 * 1024) throw new Error('Choose a CSV smaller than 12 MB.');
      const { entries, skipped } = googleEntries(await fs.promises.readFile(filename, 'utf8'));
      const all = new Map(((await this.read()) ?? []).map(entry => [vaultKey(entry), entry]));
      for (const entry of entries) {
        const previous = all.get(vaultKey(entry));
        if (!previous || previous.password !== entry.password) {
          all.set(vaultKey(entry), { ...entry, updated: this.timestamp(previous) });
        }
      }
      if (entries.length) await this.save([...all.values()]);
      return { imported: new Set(entries.map(vaultKey)).size, skipped, count: [...all.values()].filter(entry => entry.password !== null).length };
    });
  }

  async credential(origin, username) {
    return (await this.read())?.find(entry => entry.origin === origin && entry.username === username && entry.password !== null);
  }

  remove(origin, username) {
    return this.mutate(async () => {
      const entries = ((await this.read()) ?? []).map(entry => entry.origin === origin && entry.username === username
        ? { ...entry, updated: this.timestamp(entry), password: null } : entry);
      await this.save(entries);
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

  async save(entries) {
    await this.saveLocal(entries);
    if (this.brokerActive) this.pushToBroker(entries).catch(() => {});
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
    void this.loadFromBroker().then(() => this.syncDesktop());
  }

  stopDesktop() { clearInterval(this.timer); }

  setDesktopStatus(status) {
    if (this.desktopStatus === status) return;
    this.desktopStatus = status;
    this.onDesktopChange?.();
  }

  async syncDesktop() {
    if (!this.desktop || this.syncing || this.writing) return;
    this.syncing = true;
    try {
      if (!(await this.desktop.passwordPolicy()).enabled) {
        this.setDesktopStatus('');
        return;
      }
      const { logins } = await this.desktop.exchangePasswords((await this.read()) ?? []);
      if (logins && !this.writing) {
        await this.mutate(async () => {
          const current = (await this.read()) ?? [];
          // A local import or removal may have completed while Desktop was syncing.
          const merged = mergeLogins(current, logins);
          if (JSON.stringify(merged) !== JSON.stringify(current)) await this.save(merged);
        });
      }
      this.setDesktopStatus('');
    } catch (error) {
      this.setDesktopStatus('Passwords: ' + error.message);
    } finally {
      this.syncing = false;
    }
  }

  importEncrypted(filename, passphrase) {
    return this.mutate(async () => {
      const core = process.env.ATOMIC_DESKTOP_CORE;
      if (!core) throw new Error('Start Browser through its .NET host to import an encrypted vault.');
      const { local } = await runJson('dotnet', [core, 'import-vault'], { file: filename, passphrase },
        { label: 'the encrypted vault importer', milliseconds: 42_000, limit: 48 * 1024 * 1024 });
      const entries = mergeLogins((await this.read()) ?? [], local);
      await this.save(entries);
      return loginCount(entries);
    });
  }
}

function loginCount(entries) {
  return entries.filter(entry => entry.password !== null).length;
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

module.exports = { Vault, googleEntries };
