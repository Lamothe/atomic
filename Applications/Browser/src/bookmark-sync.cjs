const { randomUUID } = require('node:crypto');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { webUrl } = require('./urls.cjs');
const { BookmarkDrive, drivePath, fileLimit } = require('./bookmark-drive.cjs');

const syncDirectory = 'ATOMIC Bookmarks';
const deviceId = '[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}';
const devicePattern = new RegExp('^' + deviceId + '$');
const replicaPattern = new RegExp('^(' + deviceId + ')\\.json$');
const recordLimit = 100_000;
const maxDepth = 100;
const syncInterval = 30_000;

const same = (left, right) => JSON.stringify(left) === JSON.stringify(right);
const orderId = (left, right) => left < right ? -1 : Number(left > right);

function flatten(items, entries = new Map(), parent = null) {
  for (const [index, item] of items.entries()) {
    entries.set(item.id, {
      content: { title: item.title, url: item.url ?? null },
      position: { parent, index }
    });
    if (item.children) flatten(item.children, entries, item.id);
  }
  return entries;
}

function newer(left, right) {
  if (!left) return right;
  if (!right) return left;
  return left.counter > right.counter ||
    left.counter === right.counter && left.device >= right.device ? left : right;
}

function mergeInto(target, records) {
  for (const entry of records) {
    const previous = target.get(entry.id);
    if (previous?.deleted || entry.deleted) {
      target.set(entry.id, { id: entry.id, deleted: true });
      continue;
    }
    target.set(entry.id, {
      id: entry.id,
      content: newer(previous?.content, entry.content),
      position: newer(previous?.position, entry.position)
    });
  }
}

function materialize(records) {
  const living = new Map([...records].filter(([, entry]) => !entry.deleted && entry.content && entry.position));
  const parents = new Map();
  for (const [id, entry] of living) {
    const parent = entry.position.value.parent;
    // Keep items whose destination folder was deleted or has not arrived yet.
    parents.set(id, living.get(parent)?.content.value.url === null ? parent : null);
  }

  // Simultaneous moves can form a cycle. Break it at the same ID on every device.
  for (const id of [...parents.keys()].sort(orderId)) {
    const chain = new Set();
    let parent = id;
    while (parent !== null && !chain.has(parent) && chain.size < maxDepth) {
      chain.add(parent);
      parent = parents.get(parent);
    }
    if (parent === null) continue;
    const ancestry = [...chain];
    const route = ancestry.slice(chain.has(parent) ? ancestry.indexOf(parent) : -1);
    parents.set(route.sort(orderId)[0], null);
  }

  const children = new Map();
  for (const [id, parent] of parents) {
    if (!children.has(parent)) children.set(parent, []);
    children.get(parent).push(living.get(id));
  }

  function tree(parent) {
    return (children.get(parent) || []).sort((a, b) =>
      a.position.value.index - b.position.value.index || orderId(a.id, b.id)
    ).map(({ id, content }) => {
      const { title, url } = content.value;
      return url === null ? { id, title, children: tree(id) } : { id, title, url };
    });
  }
  return tree(null);
}

function validId(id) {
  return typeof id === 'string' && id.length > 0 && id.length <= 256;
}

function validStamp(stamp, device) {
  return stamp && (device ? stamp.device === device : typeof stamp.device === 'string' && devicePattern.test(stamp.device)) &&
    Number.isSafeInteger(stamp.counter) &&
    stamp.counter > 0 && stamp.counter < Number.MAX_SAFE_INTEGER && stamp.value;
}

function validEntry(entry, device) {
  if (!validId(entry?.id)) return false;
  if (entry.deleted === true) return true;
  if (!entry.content && !entry.position) return false;
  if (entry.content) {
    if (!validStamp(entry.content, device)) return false;
    const { title, url } = entry.content.value;
    if (typeof title !== 'string' || !title.trim() ||
      (url !== null && (typeof url !== 'string' || webUrl(url)?.href !== url))) return false;
  }
  if (entry.position) {
    if (!validStamp(entry.position, device)) return false;
    const { parent, index } = entry.position.value;
    if ((parent !== null && !validId(parent)) || !Number.isSafeInteger(index) || index < 0) return false;
  }
  return true;
}

function readReplica(contents, device, allowSeed) {
  if (contents === undefined) return [];
  if (Buffer.byteLength(contents) > fileLimit) throw new Error('A bookmark sync file is too large.');
  let data;
  try { data = JSON.parse(contents); } catch { /* A partial or invalid replica must not be merged. */ }
  if (data?.version !== 1 || !Array.isArray(data.records) || data.records.length > recordLimit ||
    !data.records.every(entry => validEntry(entry, device)) ||
    (allowSeed && data.seed !== undefined && (!Array.isArray(data.seed) || data.seed.length > recordLimit ||
      !data.seed.every(entry => validEntry(entry))))) {
    throw new Error('A bookmark sync file is invalid.');
  }
  return allowSeed && data.seed ? [...data.seed, ...data.records] : data.records;
}

async function openLocal(directory) {
  return {
    replicas: await fs.readdir(directory),
    async read(name) {
      const file = path.join(directory, name);
      try {
        if ((await fs.stat(file)).size > fileLimit) throw new Error('A bookmark sync file is too large.');
        return await fs.readFile(file, 'utf8');
      } catch (error) {
        // A folder provider may briefly remove a file while replacing it.
        if (error.code !== 'ENOENT') throw error;
      }
    },
    async write(name, contents) {
      const file = path.join(directory, name);
      const temporary = file + '.' + randomUUID() + '.tmp';
      try {
        await fs.writeFile(temporary, contents, { mode: 0o600, flag: 'wx' });
        await fs.rename(temporary, file);
      } finally {
        await fs.rm(temporary, { force: true });
      }
    }
  };
}

async function directoryExists(directory) {
  try {
    if (!(await fs.stat(directory)).isDirectory()) throw new Error('The bookmark sync path is not a folder.');
    return true;
  } catch (error) {
    if (error.code === 'ENOENT') return false;
    throw error;
  }
}

async function ensureDirectory(directory) {
  await fs.mkdir(directory, { mode: 0o700 }).catch(error => {
    if (error.code !== 'EEXIST') throw error;
  });
  if (!await directoryExists(directory)) throw new Error('The bookmark sync folder is unavailable.');
}

class BookmarkSync {
  constructor(bookmarks, onChange = () => {}, home = os.homedir(), drive = new BookmarkDrive()) {
    this.bookmarks = bookmarks;
    this.preferences = bookmarks.preferences;
    this.onChange = onChange;
    this.home = home;
    this.drive = drive;
    this.status = '';
  }

  start() {
    if (this.timer) return;
    this.timer = setInterval(() => void this.run(), syncInterval);
    this.timer.unref();
    void this.run();
  }

  stop() {
    clearInterval(this.timer);
    this.timer = null;
  }

  folderAvailable(root) {
    const drive = path.join(this.home, 'Google Drive');
    return Boolean(root && ![drive, path.join(drive, 'ATOMIC')].includes(path.resolve(root)));
  }

  source(state) {
    return state.source ?? (state.directory && this.folderAvailable(path.dirname(state.directory)) ? 'folder' : 'drive');
  }

  details(root) {
    const state = this.preferences.data.bookmarkSync;
    const source = state ? this.source(state) : this.folderAvailable(root) ? 'folder' : 'drive';
    const enabled = state?.enabled === true;
    return { enabled, source, folderAvailable: this.folderAvailable(root), path: enabled ?
      source === 'drive' ? drivePath : state.directory : '' };
  }

  migrate(state) {
    const { directory, ...next } = state;
    // Publish previously seen records with their original stamps, even when their source device
    // is no longer available. Keep our own replica ID, pending edits and deletion history.
    return { ...next, source: 'drive', seed: state.known };
  }

  async configure(root, enabled, source = this.details(root).source) {
    const previous = this.preferences.data.bookmarkSync;
    if (!enabled) {
      if (previous) this.preferences.set('bookmarkSync', { ...previous, enabled: false });
      this.status = '';
      this.onChange();
      return;
    }
    if (!['drive', 'folder'].includes(source)) throw new Error('Choose a bookmark sync source.');
    let directory;
    if (source === 'folder') {
      if (!this.folderAvailable(root)) throw new Error('Choose a non-Google Drive cloud folder first.');
      directory = path.join(root, syncDirectory);
      await ensureDirectory(directory);
    }
    let state = previous && this.source(previous) === source && (source === 'drive' || previous.directory === directory)
      ? previous : { device: randomUUID(), clock: 0, known: [], outgoing: [] };
    if (source === 'drive' && state.directory) state = this.migrate(state);
    this.preferences.set('bookmarkSync', { ...state, source, ...(directory ? { directory } : {}), enabled: true });
    this.status = '';
    this.onChange();
    await this.run();
  }

  async run() {
    let state = this.preferences.data.bookmarkSync;
    if (this.pending || !state?.enabled) return;
    const useDrive = this.source(state) === 'drive';
    this.pending = true;
    try {
      if (useDrive && state.directory) {
        state = this.migrate(state);
        this.preferences.set('bookmarkSync', state);
      }
      const storage = useDrive ? await this.drive.open(state.folder) : await openLocal(state.directory);
      await this.exchange(state, storage, useDrive);
      if (this.preferences.data.bookmarkSync?.enabled) this.setStatus('Bookmark sync is up to date.');
    } catch (error) {
      if (!this.preferences.data.bookmarkSync?.enabled) return;
      this.setStatus(!useDrive && ['ENOENT', 'ENOTCONN'].includes(error.code)
        ? 'Waiting for the cloud folder. Bookmark edits are saved on this device.'
        : 'Bookmark sync paused. ' + (error.code ? 'Check the cloud folder.' : error.message));
    } finally {
      this.pending = false;
    }
  }

  setStatus(status) {
    if (this.status === status) return;
    this.status = status;
    this.onChange();
  }

  async exchange(state, storage, useDrive) {
    const { device } = state;
    if (!devicePattern.test(device)) throw new Error('The bookmark sync device ID is invalid.');
    const known = new Map(state.known.map(entry => [entry.id, entry]));
    const baseline = flatten(materialize(known));
    let currentReplica;
    for (const name of storage.replicas) {
      const match = replicaPattern.exec(name);
      if (!match) continue;
      const contents = await storage.read(name);
      if (match[1] === device) currentReplica = contents;
      mergeInto(known, readReplica(contents, match[1], useDrive));
    }
    if (this.preferences.data.bookmarkSync !== state) return;

    const current = flatten(this.bookmarks.items);
    const outgoing = new Map(state.outgoing.map(entry => [entry.id, entry]));
    let clock = state.clock;
    for (const entry of known.values()) {
      clock = Math.max(clock, entry.content?.counter || 0, entry.position?.counter || 0);
    }
    const changes = [];
    for (const [id, value] of current) {
      const before = baseline.get(id);
      const change = { id };
      for (const field of ['content', 'position']) {
        if (!same(before?.[field], value[field])) change[field] = { counter: ++clock, device, value: value[field] };
      }
      if (change.content || change.position) changes.push(change);
    }
    for (const id of baseline.keys()) {
      if (!current.has(id)) changes.push({ id, deleted: true });
    }
    mergeInto(outgoing, changes);
    mergeInto(known, outgoing.values());
    if (known.size > recordLimit || outgoing.size > recordLimit) throw new Error('There are too many bookmarks to sync.');

    const next = { ...state, ...(useDrive ? { folder: storage.id } : {}), clock, known: [...known.values()], outgoing: [...outgoing.values()] };
    const items = materialize(known);
    const changed = !same(this.bookmarks.items, items);
    const seed = useDrive && next.seed?.length ? next.seed : undefined;
    const contents = JSON.stringify({ version: 1, records: next.outgoing, seed });
    if (Buffer.byteLength(contents) > fileLimit) throw new Error('There are too many bookmarks to sync.');
    if (changed || !same(state, next)) this.bookmarks.applySync(items, next, changed);
    if (changed) this.onChange();

    // Persist local edits and tombstones before publishing so a failed upload can be retried.
    if ((next.outgoing.length || seed) && currentReplica !== contents) {
      await storage.write(device + '.json', contents);
    }
  }
}

module.exports = { BookmarkSync };
