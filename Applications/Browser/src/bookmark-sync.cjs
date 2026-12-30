const { randomUUID } = require('node:crypto');
const { webUrl } = require('./urls.cjs');
const { drivePath, fileLimit } = require('./bookmark-drive.cjs');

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

function readReplica(contents, device) {
  if (contents === undefined) return [];
  if (Buffer.byteLength(contents) > fileLimit) throw new Error('A bookmark sync file is too large.');
  let data;
  try { data = JSON.parse(contents); } catch { /* A partial or invalid replica must not be merged. */ }
  if (data?.version !== 1 || !Array.isArray(data.records) || data.records.length > recordLimit ||
    !data.records.every(entry => validEntry(entry, device)) ||
    (data.seed !== undefined && (!Array.isArray(data.seed) || data.seed.length > recordLimit ||
      !data.seed.every(entry => validEntry(entry))))) {
    throw new Error('A bookmark sync file is invalid.');
  }
  return data.seed ? [...data.seed, ...data.records] : data.records;
}

class BookmarkSync {
  constructor(bookmarks, onChange = () => {}, drive = null) {
    this.bookmarks = bookmarks;
    this.preferences = bookmarks.preferences;
    this.onChange = onChange;
    this.drive = drive;
    this.status = '';
  }

  start() {
    if (!this.drive || this.timer) return;
    this.timer = setInterval(() => void this.run(), syncInterval);
    this.timer.unref();
    void this.run();
  }

  stop() {
    clearInterval(this.timer);
    this.timer = null;
  }

  details() {
    const enabled = this.preferences.data.bookmarkSync?.enabled === true;
    return { enabled, path: enabled ? drivePath : '' };
  }

  migrate(state) {
    const { directory, ...next } = state;
    // Carry over previously seen replicas, including deletions, without reading a mount.
    return { ...next, source: 'drive', seed: state.known };
  }

  async configure(enabled) {
    if (!this.drive) throw new Error('Enable ATOMIC Desktop integration to sync bookmarks.');
    const previous = this.preferences.data.bookmarkSync;
    const state = previous ?? { source: 'drive', device: randomUUID(), clock: 0, known: [], outgoing: [] };
    this.preferences.set('bookmarkSync', { ...state, enabled });
    this.status = '';
    this.onChange();
    if (enabled) await this.run();
  }

  async run() {
    let state = this.preferences.data.bookmarkSync;
    if (!this.drive || this.pending || !state?.enabled) return;
    this.pending = true;
    try {
      if (state.directory) {
        state = this.migrate(state);
        this.preferences.set('bookmarkSync', state);
      }
      const storage = await this.drive.open(state.folder);
      await this.exchange(state, storage);
      if (this.preferences.data.bookmarkSync?.enabled) this.setStatus('Bookmark sync is up to date.');
    } catch (error) {
      if (this.preferences.data.bookmarkSync?.enabled) this.setStatus('Bookmark sync paused. ' + error.message);
    } finally {
      this.pending = false;
    }
  }

  setStatus(status) {
    if (this.status === status) return;
    this.status = status;
    this.onChange();
  }

  async exchange(state, storage) {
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
      mergeInto(known, readReplica(contents, match[1]));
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

    const next = { ...state, folder: storage.id, clock, known: [...known.values()], outgoing: [...outgoing.values()] };
    const items = materialize(known);
    const changed = !same(this.bookmarks.items, items);
    const seed = next.seed?.length ? next.seed : undefined;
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
