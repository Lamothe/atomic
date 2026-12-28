const { createHash, randomUUID } = require('node:crypto');
const { existsSync, readFileSync, readdirSync, rmSync, statSync } = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { webUrl } = require('./urls.cjs');
const { privateWrite } = require('./profile.cjs');

const legacyChromeFolder = 'chrome-bookmarks';
const bookmarkFileLimit = 32 * 1024 * 1024;

function folder(title, children = [], id = randomUUID()) {
  return { id, title, children };
}

function find(items, predicate) {
  for (const [index, item] of items.entries()) {
    if (predicate(item)) return { items, index, item };
    if (item.children) {
      const result = find(item.children, predicate);
      if (result) return result;
    }
  }
  return null;
}

function bookmarkTrail(items, id) {
  if (id === null) return [];
  for (const item of items) {
    if (!item.children) continue;
    if (item.id === id) return [item];
    const nested = bookmarkTrail(item.children, id);
    if (nested) return [item, ...nested];
  }
  return null;
}

function contents(items, folderId) {
  if (folderId == null) return items;
  const match = find(items, item => item.id === folderId && item.children);
  if (!match) throw new Error('That bookmark folder could not be found.');
  return match.item.children;
}

function normalize(items, seen = new Set()) {
  if (!Array.isArray(items)) return [];
  return items.flatMap(item => {
    if (!item || typeof item !== 'object') return [];
    const url = webUrl(item.url);
    if (!Array.isArray(item.children) && !url) return [];
    const id = typeof item.id === 'string' && item.id && !seen.has(item.id) ? item.id : randomUUID();
    seen.add(id);
    const title = typeof item.title === 'string' && item.title.trim() ? item.title : url?.hostname || 'Folder';
    if (Array.isArray(item.children)) return [folder(title, normalize(item.children, seen), id)];
    return [{ id, title, url: url.href }];
  });
}

function chromeLocations() {
  const home = os.homedir();
  if (process.platform === 'win32') {
    const local = process.env.LOCALAPPDATA || path.join(home, 'AppData', 'Local');
    return ['Chrome', 'Chrome Beta', 'Chrome Dev', 'Chrome SxS'].map(name =>
      path.join(local, 'Google', name, 'User Data'));
  }
  if (process.platform === 'darwin') {
    return ['Chrome', 'Chrome Beta', 'Chrome Dev', 'Chrome Canary'].map(name =>
      path.join(home, 'Library', 'Application Support', 'Google', name));
  }
  const config = process.env.CHROME_CONFIG_HOME || process.env.XDG_CONFIG_HOME || path.join(home, '.config');
  return [
    ...['google-chrome', 'google-chrome-beta', 'google-chrome-unstable', 'google-chrome-canary'].map(name =>
      path.join(config, name)),
    path.join(home, '.var', 'app', 'com.google.Chrome', 'config', 'google-chrome')
  ];
}

function chromeBookmarkFiles() {
  const locations = new Set(chromeLocations());
  if (process.env.CHROME_USER_DATA_DIR) locations.add(path.resolve(process.env.CHROME_USER_DATA_DIR));
  const files = [];
  for (const directory of locations) {
    let profiles;
    try {
      profiles = readdirSync(directory, { withFileTypes: true });
    } catch (error) {
      if (['ENOENT', 'ENOTDIR', 'EACCES'].includes(error.code)) continue;
      throw error;
    }
    for (const profile of profiles) {
      if (!profile.isDirectory() || !/^(Default|Profile \d+)$/.test(profile.name)) continue;
      for (const filename of ['Bookmarks', 'AccountBookmarks']) {
        const file = path.join(directory, profile.name, filename);
        try {
          if (statSync(file).isFile()) files.push(file);
        } catch (error) {
          if (!['ENOENT', 'EACCES'].includes(error.code)) throw error;
        }
      }
    }
  }
  return files.sort();
}

function importedId(scope, key) {
  return 'chrome-' + createHash('sha256').update(scope + '\0' + key).digest('hex').slice(0, 32);
}

function readChromeBookmarks(file) {
  if (statSync(file).size > bookmarkFileLimit) throw new Error('The Chrome bookmark store is too large.');
  const data = JSON.parse(readFileSync(file, 'utf8'));
  if (!data?.roots || typeof data.roots !== 'object') throw new Error('Invalid Chrome bookmarks.');
  const ids = new Set();
  let count = 0;
  let skipped = 0;

  function convert(node, location, depth) {
    if (!node || typeof node !== 'object' || depth > 100) return null;
    let id = importedId(file, node.guid ? 'guid:' + node.guid : 'node:' + location);
    if (ids.has(id)) id = importedId(file, 'duplicate:' + location);
    ids.add(id);
    const name = typeof node.name === 'string' ? node.name.trim() : '';
    if (node.type === 'folder' && Array.isArray(node.children)) {
      const children = node.children.flatMap((child, index) => convert(child, location + '/' + index, depth + 1) || []);
      return folder(name || 'Folder', children, id);
    }
    if (node.type !== 'url') return null;
    const url = webUrl(node.url);
    if (!url) {
      skipped++;
      return null;
    }
    count++;
    return { id, title: name || url.hostname, url: url.href };
  }

  const root = data.roots.bookmark_bar;
  const bar = root?.type === 'folder' ? convert(root, 'bookmark_bar', 0) : null;
  return { entries: bar?.children || [], barId: bar?.id, count, skipped };
}

function readChromeBars(files = chromeBookmarkFiles()) {
  if (!files.length) throw new Error('No local Chrome bookmarks were found.');
  const entries = [];
  const barIds = [];
  let total = 0;
  let skipped = 0;
  let unavailable = 0;
  for (const file of files) {
    let result;
    try {
      result = readChromeBookmarks(file);
    } catch {
      unavailable++;
      continue;
    }
    if (result.barId) barIds.push(result.barId);
    entries.push(...result.entries);
    total += result.count;
    skipped += result.skipped;
  }
  if (!total) throw new Error('No readable web bookmarks were found in the Chrome Bookmarks bar.');
  return { entries, barIds, total, skipped, unavailable };
}

function localBookmarks(items) {
  return items.flatMap(item => /^chrome-[\da-f]{32}$/.test(item.id) ? localBookmarks(item.children || []) : [item]);
}

function promoteLegacyChromeBar(items, barIds, preferences) {
  const legacy = find(items, item => item.id === legacyChromeFolder && item.children);
  if (!legacy) return;

  const archive = path.join(path.dirname(preferences.filename), 'chrome-bookmarks-before-bar-only.json');
  if (!existsSync(archive)) privateWrite(archive, JSON.stringify(legacy.item));

  const promoted = [];
  for (const id of new Set(barIds)) {
    const bar = find(legacy.item.children, item => item.id === id && item.children);
    if (!bar) continue;
    promoted.push(...bar.item.children);
    bar.items.splice(bar.index, 1);
  }
  promoted.push(...localBookmarks(legacy.item.children));
  const at = legacy.items === items ? legacy.index : items.length;
  legacy.items.splice(legacy.index, 1);
  items.splice(at, 0, ...promoted);
}

function merge(items, incoming) {
  const index = new Map();
  function register(entries) {
    for (const item of entries) {
      index.set(item.id, item);
      if (item.children) register(item.children);
    }
  }
  register(items);

  let added = 0;
  function add(destination, entries) {
    for (const entry of entries) {
      let existing = index.get(entry.id);
      if (entry.children) {
        if (!existing) {
          existing = folder(entry.title, [], entry.id);
          destination.push(existing);
          index.set(existing.id, existing);
        }
        if (existing.children) add(existing.children, entry.children);
      } else if (!existing) {
        destination.push(entry);
        index.set(entry.id, entry);
        added++;
      }
    }
  }
  add(items, incoming);
  return added;
}

class Bookmarks {
  constructor(preferences) {
    this.preferences = preferences;
    this.items = normalize(preferences.data.bookmarks);
    this.revision = 0;
  }

  save(items) {
    this.preferences.set('bookmarks', items);
    this.items = items;
    this.revision++;
  }

  applySync(items, bookmarkSync, changed) {
    this.preferences.update({ bookmarks: items, bookmarkSync });
    if (changed) {
      this.items = items;
      this.revision++;
    }
  }

  has(url) {
    const address = webUrl(url)?.href;
    return Boolean(address && find(this.items, item => item.url === address));
  }

  get(id) {
    return find(this.items, item => item.id === id)?.item;
  }

  folderTrail(id) {
    return bookmarkTrail(this.items, id);
  }

  origins() {
    const origins = new Set();
    function visit(items) {
      for (const item of items) {
        if (item.children) visit(item.children);
        else origins.add(new URL(item.url).origin);
      }
    }
    visit(this.items);
    return origins;
  }

  toggle(url, title) {
    const address = webUrl(url);
    if (!address) return;
    const items = structuredClone(this.items);
    const existing = find(items, item => item.url === address.href);
    if (existing) existing.items.splice(existing.index, 1);
    else items.push({ id: randomUUID(), url: address.href, title: title || address.hostname });
    this.save(items);
    return !existing;
  }

  createFolder(parentId, name) {
    const title = typeof name === 'string' && name.trim();
    if (!title || title.length > 120) throw new Error('Enter a folder name up to 120 characters.');
    const items = structuredClone(this.items);
    const created = folder(title);
    contents(items, parentId).push(created);
    this.save(items);
    return created.id;
  }

  move(id, destinationId, beforeId = null) {
    const items = structuredClone(this.items);
    const source = find(items, item => item.id === id);
    if (!source) throw new Error('That bookmark or folder could not be found.');
    if (source.item.id === destinationId ||
        source.item.children && find(source.item.children, item => item.id === destinationId)) {
      throw new Error('Choose a folder outside the item you are moving.');
    }
    const destination = contents(items, destinationId);
    let position = beforeId == null ? destination.length : destination.findIndex(item => item.id === beforeId);
    if (position < 0) throw new Error('That bookmark position is no longer available.');
    if (destination === source.items) {
      if (position > source.index) position--;
      if (position === source.index) return;
    }
    source.items.splice(source.index, 1);
    destination.splice(position, 0, source.item);
    this.save(items);
  }

  edit(id, name, address) {
    const title = typeof name === 'string' && name.trim();
    if (!title) throw new Error('Enter a title.');
    const items = structuredClone(this.items);
    const match = find(items, item => item.id === id);
    if (!match) throw new Error('That bookmark or folder could not be found.');
    if (match.item.title !== title && title.length > 120) throw new Error('Enter a title up to 120 characters.');
    const originalUrl = match.item.url;
    let url = originalUrl;
    if (address !== undefined) {
      if (!originalUrl) throw new Error('Folders do not have a web address.');
      const target = typeof address === 'string' && webUrl(address.trim());
      if (!target) throw new Error('Enter an HTTP or HTTPS address without credentials.');
      url = target.href;
    }
    if (match.item.title === title && url === originalUrl) return false;
    match.item.title = title;
    if (url !== originalUrl) match.item.url = url;
    this.save(items);
    return url !== originalUrl;
  }

  remove(id) {
    const items = structuredClone(this.items);
    const match = find(items, item => item.id === id);
    if (!match) throw new Error('That bookmark or folder could not be found.');
    match.items.splice(match.index, 1);
    this.save(items);
  }

  mergeChromeBar(entries, barIds) {
    const items = structuredClone(this.items);
    promoteLegacyChromeBar(items, barIds, this.preferences);
    const imported = merge(items, entries);
    if (imported || JSON.stringify(items) !== JSON.stringify(this.items)) this.save(items);
    return imported;
  }

  importChrome(files) {
    const { entries, barIds, ...counts } = readChromeBars(files);
    return { imported: this.mergeChromeBar(entries, barIds), ...counts };
  }
}

function stageChromeBookmarks(directory, files) {
  const { entries, barIds, ...counts } = readChromeBars(files);
  const filename = path.join(directory, 'pending-chrome-bookmarks-' + randomUUID() + '.json');
  privateWrite(filename, JSON.stringify({ version: 2, entries, barIds }));
  return { imported: counts.total, ...counts, nextLaunch: true };
}

function applyStagedChromeBookmarks(directory, bookmarks) {
  for (const name of readdirSync(directory).sort()) {
    if (!/^pending-chrome-bookmarks-[\da-f-]{36}\.json$/.test(name)) continue;
    const filename = path.join(directory, name);
    try {
      const data = JSON.parse(readFileSync(filename, 'utf8'));
      if (Array.isArray(data) && data[0]?.id === legacyChromeFolder) {
        bookmarks.importChrome();
      } else if (data?.version === 2 && Array.isArray(data.barIds) && Array.isArray(data.entries)) {
        bookmarks.mergeChromeBar(normalize(data.entries), data.barIds);
      } else {
        continue;
      }
      rmSync(filename, { force: true });
    } catch {
      console.error('Could not apply a staged Chrome bookmark import. It remains available for the next launch.');
    }
  }
}

module.exports = { Bookmarks, stageChromeBookmarks, applyStagedChromeBookmarks };
