const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { Bookmarks } = require('../src/bookmarks.cjs');
const { BookmarkSync } = require('../src/bookmark-sync.cjs');
const { Preferences } = require('../src/profile.cjs');

async function setup(t) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-bookmark-sync-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));
  const cloud = path.join(root, 'cloud');
  await fs.mkdir(cloud);

  async function device(name, items) {
    const profile = path.join(root, name);
    await fs.mkdir(profile, { recursive: true });
    const preferences = new Preferences(profile);
    if (items) preferences.set('bookmarks', items);
    const bookmarks = new Bookmarks(preferences);
    const sync = new BookmarkSync(bookmarks, undefined, root);
    return { bookmarks, preferences, sync };
  }

  return { root, cloud, device };
}

function link(id) {
  return { id, title: id, url: 'https://example.com/' + id };
}

test('sync combines both existing trees, exchanges offline edits and retains deletions after restart', async t => {
  const { cloud, device } = await setup(t);
  let mercury = await device('mercury', [link('one'), { id: 'folder', title: 'Places', children: [link('two')] }]);
  const silver = await device('silver', [link('three')]);
  await mercury.sync.configure(cloud, true);
  await silver.sync.configure(cloud, true);
  await mercury.sync.run();
  assert.deepEqual(mercury.bookmarks.items, silver.bookmarks.items);
  assert.deepEqual(mercury.bookmarks.items.map(item => item.id).sort(), ['folder', 'one', 'three']);
  assert.equal(mercury.bookmarks.items.find(item => item.id === 'folder').children[0].id, 'two');

  const directory = mercury.preferences.data.bookmarkSync.directory;
  await fs.rename(directory, directory + '-offline');
  mercury.bookmarks.edit('one', 'Renamed');
  silver.bookmarks.remove('three');
  silver.bookmarks.move('one', 'folder');
  await silver.sync.run();
  assert.match(silver.sync.status, /Waiting for the cloud folder/);
  await assert.rejects(fs.stat(directory), { code: 'ENOENT' });
  mercury = await device('mercury');
  await fs.rename(directory + '-offline', directory);
  await Promise.all([mercury.sync.run(), silver.sync.run()]);
  await Promise.all([mercury.sync.run(), silver.sync.run()]);
  assert.deepEqual(mercury.bookmarks.items, silver.bookmarks.items);
  assert.equal(mercury.bookmarks.items.length, 1);
  const moved = mercury.bookmarks.items[0].children.find(item => item.id === 'one');
  assert.equal(moved.title, 'Renamed');

  const restart = await device('silver');
  await restart.sync.run();
  assert.deepEqual(restart.bookmarks.items, mercury.bookmarks.items);
  assert.equal(restart.sync.status, 'Bookmark sync is up to date.');
});

test('concurrent folder moves converge without a cycle or lost links', async t => {
  const { cloud, device } = await setup(t);
  const a = await device('a', [
    { id: 'first', title: 'First', children: [link('one')] },
    { id: 'second', title: 'Second', children: [link('two')] }
  ]);
  const b = await device('b', []);
  await a.sync.configure(cloud, true);
  await b.sync.configure(cloud, true);

  a.bookmarks.move('first', 'second');
  b.bookmarks.move('second', 'first');
  await Promise.all([a.sync.run(), b.sync.run()]);
  await Promise.all([a.sync.run(), b.sync.run()]);
  assert.deepEqual(a.bookmarks.items, b.bookmarks.items);
  assert.equal(a.bookmarks.items.length, 1);
  assert.equal(a.bookmarks.has(link('one').url), true);
  assert.equal(a.bookmarks.has(link('two').url), true);
});

test('disabling sync keeps local changes until explicitly re-enabled', async t => {
  const { cloud, device } = await setup(t);
  const a = await device('a', [link('one')]);
  const b = await device('b', []);
  await a.sync.configure(cloud, true);
  await b.sync.configure(cloud, true);
  await a.sync.configure(cloud, false);
  a.bookmarks.remove('one');
  await a.sync.run();
  await b.sync.run();
  assert.deepEqual(b.bookmarks.items, [link('one')]);

  await a.sync.configure(cloud, true);
  await b.sync.run();
  assert.deepEqual(b.bookmarks.items, []);
});

test('new Google Drive bookmark sync uses ATOMIC regardless of which Drive folder is selected', async t => {
  const { root, device } = await setup(t);
  const drive = path.join(root, 'Google Drive');
  const atomic = path.join(drive, 'ATOMIC');
  const preferred = path.join(atomic, 'ATOMIC Bookmarks');
  await fs.mkdir(drive);
  const a = await device('a', [link('one')]);
  const b = await device('b', []);
  await a.sync.configure(drive, true);
  await b.sync.configure(atomic, true);
  assert.equal(a.preferences.data.bookmarkSync.directory, preferred);
  assert.equal(b.preferences.data.bookmarkSync.directory, preferred);
  assert.deepEqual(b.bookmarks.items, [link('one')]);
  assert.deepEqual(await fs.readdir(drive), ['ATOMIC']);
});

test('legacy bookmarks follow a folder move without losing pending changes or replica identity', async t => {
  const { root, device } = await setup(t);
  const drive = path.join(root, 'Google Drive');
  const legacy = path.join(drive, 'ATOMIC Bookmarks');
  const preferred = path.join(drive, 'ATOMIC', 'ATOMIC Bookmarks');
  await fs.mkdir(legacy, { recursive: true });
  const a = await device('a', [link('one'), link('two')]);
  const b = await device('b', []);
  await a.sync.configure(drive, true);
  await b.sync.configure(drive, true);
  const before = a.preferences.data.bookmarkSync;
  assert.equal(before.directory, legacy);
  assert.deepEqual(b.bookmarks.items, [link('one'), link('two')]);

  await fs.mkdir(preferred, { recursive: true });
  a.bookmarks.remove('one');
  await a.sync.run();
  assert.match(a.sync.status, /Two Google Drive bookmark folders/);
  assert.equal(a.preferences.data.bookmarkSync, before);
  assert.deepEqual(await fs.readdir(preferred), []);
  await fs.rmdir(preferred);
  await fs.rename(legacy, preferred);

  await a.sync.run();
  await b.sync.run();
  assert.equal(a.preferences.data.bookmarkSync.directory, preferred);
  assert.equal(a.preferences.data.bookmarkSync.device, before.device);
  assert.deepEqual(b.bookmarks.items, [link('two')]);
  assert.deepEqual(await fs.readdir(drive), ['ATOMIC']);
});
