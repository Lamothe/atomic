const { randomUUID } = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const { webUrl } = require('./urls.cjs');

const syncDirectory = 'ATOMIC Bookmarks';
const devicePattern = /^[a-f0-9-]{36}$/;
const replicaPattern = /^([a-f0-9-]{36})\.json$/;
const fileLimit = 32 * 1024 * 1024;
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
  return stamp && stamp.device === device && Number.isSafeInteger(stamp.counter) &&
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

async function readReplica(directory, name, device) {
  const file = path.join(directory, name);
  try {
    if ((await fs.stat(file)).size > fileLimit) throw new Error('A bookmark sync file is too large.');
    const contents = await fs.readFile(file, 'utf8');
    const data = JSON.parse(contents);
    if (data?.version !== 1 || !Array.isArray(data.records) || data.records.length > recordLimit ||
      !data.records.every(entry => validEntry(entry, device))) {
      throw new Error('A bookmark sync file is invalid.');
    }
    return { contents, records: data.records };
  } catch (error) {
    // A provider may briefly remove a file while replacing it.
    if (error.code === 'ENOENT') return { records: [] };
    throw error;
  }
}

async function writeReplica(file, contents) {
  if (Buffer.byteLength(contents) > fileLimit) throw new Error('There are too many bookmarks to sync.');
  const temporary = file + '.' + randomUUID() + '.tmp';
  try {
    await fs.writeFile(temporary, contents, { mode: 0o600, flag: 'wx' });
    await fs.rename(temporary, file);
  } finally {
    await fs.rm(temporary, { force: true });
  }
}

class BookmarkSync {
  constructor(bookmarks, onChange = () => {}) {
    this.bookmarks = bookmarks;
    this.preferences = bookmarks.preferences;
    this.onChange = onChange;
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

  async configure(root, enabled) {
    const previous = this.preferences.data.bookmarkSync;
    if (!enabled) {
      if (previous) this.preferences.set('bookmarkSync', { ...previous, enabled: false });
      this.status = '';
      this.onChange();
      return;
    }
    if (!root) throw new Error('Choose a cloud folder first.');
    const directory = path.join(root, syncDirectory);
    await fs.mkdir(directory, { mode: 0o700, recursive: false }).catch(error => {
      if (error.code !== 'EEXIST') throw error;
    });
    if (!(await fs.stat(directory)).isDirectory()) throw new Error('The bookmark sync path is not a folder.');
    const state = previous?.directory === directory ? previous :
      { directory, device: randomUUID(), clock: 0, known: [], outgoing: [] };
    this.preferences.set('bookmarkSync', { ...state, enabled: true });
    await this.run();
  }

  async run() {
    if (this.pending || !this.preferences.data.bookmarkSync?.enabled) return;
    const state = this.preferences.data.bookmarkSync;
    const previous = this.status;
    this.pending = true;
    try {
      await this.exchange(state);
      if (!this.preferences.data.bookmarkSync?.enabled) return;
      this.status = 'Bookmark sync is up to date.';
      if (previous !== this.status) this.onChange();
    } catch (error) {
      if (!this.preferences.data.bookmarkSync?.enabled) return;
      this.status = error.code === 'ENOENT' || error.code === 'ENOTCONN'
        ? 'Waiting for the cloud folder. Bookmark edits are saved on this device.'
        : 'Bookmark sync paused. ' + (error.code ? 'Check the cloud folder.' : error.message);
      if (previous !== this.status) this.onChange();
    } finally {
      this.pending = false;
    }
  }

  async exchange(state) {
    const { directory, device } = state;
    if (!devicePattern.test(device)) throw new Error('The bookmark sync device ID is invalid.');
    const available = await fs.readdir(directory);
    const known = new Map(state.known.map(entry => [entry.id, entry]));
    const baseline = flatten(materialize(known));
    let currentReplica;
    for (const name of available) {
      const match = replicaPattern.exec(name);
      if (!match) continue;
      const replica = await readReplica(directory, name, match[1]);
      if (match[1] === device) currentReplica = replica.contents;
      mergeInto(known, replica.records);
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

    const next = { ...state, clock, known: [...known.values()], outgoing: [...outgoing.values()] };
    const items = materialize(known);
    const changed = !same(this.bookmarks.items, items);
    const contents = JSON.stringify({ version: 1, records: next.outgoing });
    if (Buffer.byteLength(contents) > fileLimit) throw new Error('There are too many bookmarks to sync.');
    if (changed || !same(state, next)) this.bookmarks.applySync(items, next, changed);
    if (changed) this.onChange();

    // Persist local edits and tombstones before publishing so a failed mount write can be retried.
    if (next.outgoing.length && currentReplica !== contents) {
      await writeReplica(path.join(directory, device + '.json'), contents);
    }
  }
}

module.exports = { BookmarkSync };
