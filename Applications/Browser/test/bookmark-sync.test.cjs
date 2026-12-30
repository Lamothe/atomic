const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { Bookmarks } = require('../src/bookmarks.cjs');
const { BookmarkSync } = require('../src/bookmark-sync.cjs');
const { BookmarkDrive, drivePath } = require('../src/bookmark-drive.cjs');
const { Preferences } = require('../src/profile.cjs');

async function setup(t, drive = mockDrive().drive) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-bookmark-sync-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));

  async function device(name, items, integration = true) {
    const profile = path.join(root, name);
    await fs.mkdir(profile, { recursive: true });
    const preferences = new Preferences(profile);
    if (items) preferences.set('bookmarks', items);
    const bookmarks = new Bookmarks(preferences);
    const sync = new BookmarkSync(bookmarks, undefined, integration ? drive : null);
    return { bookmarks, preferences, sync };
  }

  return { root, device };
}

function link(id) {
  return { id, title: id, url: 'https://example.com/' + id };
}

test('sync combines both existing trees, exchanges offline edits and retains deletions after restart', async t => {
  const { connection, drive } = mockDrive();
  const { device } = await setup(t, drive);
  let mercury = await device('mercury', [link('one'), { id: 'folder', title: 'Places', children: [link('two')] }]);
  const silver = await device('silver', [link('three')]);
  await mercury.sync.configure(true);
  await silver.sync.configure(true);
  await mercury.sync.run();
  assert.deepEqual(mercury.bookmarks.items, silver.bookmarks.items);
  assert.deepEqual(mercury.bookmarks.items.map(item => item.id).sort(), ['folder', 'one', 'three']);
  assert.equal(mercury.bookmarks.items.find(item => item.id === 'folder').children[0].id, 'two');

  connection.offline = true;
  mercury.bookmarks.edit('one', 'Renamed');
  silver.bookmarks.remove('three');
  silver.bookmarks.move('one', 'folder');
  await silver.sync.run();
  assert.match(silver.sync.status, /Bookmark sync paused/);
  mercury = await device('mercury');
  connection.offline = false;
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
  const { device } = await setup(t);
  const a = await device('a', [
    { id: 'first', title: 'First', children: [link('one')] },
    { id: 'second', title: 'Second', children: [link('two')] }
  ]);
  const b = await device('b', []);
  await a.sync.configure(true);
  await b.sync.configure(true);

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
  const { device } = await setup(t);
  const a = await device('a', [link('one')]);
  const b = await device('b', []);
  await a.sync.configure(true);
  await b.sync.configure(true);
  await a.sync.configure(false);
  a.bookmarks.remove('one');
  await a.sync.run();
  await b.sync.run();
  assert.deepEqual(b.bookmarks.items, [link('one')]);

  await a.sync.configure(true);
  await b.sync.run();
  assert.deepEqual(b.bookmarks.items, []);
});

function mockDrive() {
  const replicas = new Map();
  const connection = { folder: 'test-folder', offline: false, failWrite: false, writes: 0, reads: 0 };
  const drive = new BookmarkDrive(async ({ operation, folder, name, contents }) => {
    if (connection.offline) throw new Error('Connect your Google account first.');
    if (folder && folder !== connection.folder) throw new Error('The original bookmark folder is unavailable.');
    if (operation === 'open') return { folder: connection.folder, replicas: [...replicas].map(([name, file]) =>
      ({ id: name, name, version: file.version })) };
    assert.equal(folder, connection.folder);
    if (operation === 'read') {
      connection.reads++;
      return { contents: replicas.get(name)?.contents ?? null };
    }
    assert.equal(operation, 'write');
    if (connection.failWrite) throw new Error('Could not reach Google Drive.');
    connection.writes++;
    replicas.set(name, { contents, version: String(connection.writes) });
    return { ok: true };
  });
  return { connection, drive, replicas };
}

test('Drive exchanges replicas without a mount, retries failed uploads and stays with the original folder', async t => {
  const { connection, drive } = mockDrive();
  const { root, device } = await setup(t, drive);
  const a = await device('a', [link('one'), { ...link('two'), title: 'São Paulo 🌏' }]);
  const b = await device('b', []);
  await a.sync.configure(true);
  await b.sync.configure(true);
  assert.equal(a.sync.details().path, drivePath);
  assert.equal(a.preferences.data.bookmarkSync.folder, 'test-folder');
  assert.deepEqual(b.bookmarks.items, a.bookmarks.items);
  assert.equal(connection.writes, 1);
  await a.sync.run();
  const reads = connection.reads;
  await a.sync.run();
  assert.equal(connection.reads, reads);
  assert.equal(connection.writes, 1);
  await assert.rejects(fs.stat(path.join(root, 'Google Drive')), { code: 'ENOENT' });

  connection.offline = true;
  a.bookmarks.remove('one');
  await a.sync.run();
  assert.match(a.sync.status, /Connect your Google account/);
  assert.equal(a.bookmarks.get('one'), undefined);
  connection.offline = false;
  connection.failWrite = true;
  await a.sync.run();
  assert.match(a.sync.status, /Could not reach Google Drive/);
  assert.ok(a.preferences.data.bookmarkSync.outgoing.some(entry => entry.id === 'one' && entry.deleted));
  connection.failWrite = false;
  const reopened = await device('a');
  await reopened.sync.run();
  await b.sync.run();
  assert.equal(connection.writes, 2);
  assert.deepEqual(b.bookmarks.items, reopened.bookmarks.items);
  assert.equal(b.bookmarks.get('one'), undefined);

  connection.folder = 'different-account-folder';
  reopened.bookmarks.edit('two', 'Saved locally');
  await reopened.sync.run();
  assert.match(reopened.sync.status, /original bookmark folder/);
  assert.equal(connection.writes, 2);
  assert.equal(reopened.bookmarks.get('two').title, 'Saved locally');
});

for (const layout of ['root', 'ATOMIC']) {
  test(`migrates the old ${layout} Drive profile without reading the mount or losing other replicas' history`, async t => {
    const { drive, replicas } = mockDrive();
    const { root, device } = await setup(t, drive);
    const oldDevice = await device('old', [link('remote-only'), link('deleted')]);
    const migrating = await device('migrating', [link('kept')]);
    await oldDevice.sync.configure(true);
    await migrating.sync.configure(true);
    migrating.bookmarks.remove('deleted');
    await migrating.sync.run();
    const { source, ...oldState } = migrating.preferences.data.bookmarkSync;
    const mount = path.join(root, 'Google Drive');
    const oldDirectory = path.join(mount, layout === 'ATOMIC' ? 'ATOMIC' : '', 'ATOMIC Bookmarks');
    migrating.preferences.set('bookmarkSync', { ...oldState, directory: oldDirectory });
    migrating.bookmarks.edit('kept', 'Pending edit');
    // Only the browser profile remains; the old filesystem is not mounted.
    const reopened = await device('migrating');
    await reopened.sync.run();
    const next = reopened.preferences.data.bookmarkSync;
    assert.equal(next.source, 'drive');
    assert.equal(next.directory, undefined);
    assert.equal(next.device, oldState.device);
    assert.ok(next.clock > oldState.clock);
    const uploaded = JSON.parse(Buffer.from(replicas.get(next.device + '.json').contents, 'base64'));
    assert.equal(uploaded.seed.find(entry => entry.id === 'remote-only').content.device, oldDevice.preferences.data.bookmarkSync.device);
    assert.ok(uploaded.seed.find(entry => entry.id === 'deleted').deleted);
    await assert.rejects(fs.stat(mount), { code: 'ENOENT' });

    const newDevice = await device('new');
    await newDevice.sync.configure(true);
    assert.deepEqual(newDevice.bookmarks.items, reopened.bookmarks.items);
    assert.equal(newDevice.bookmarks.get('kept').title, 'Pending edit');
    assert.deepEqual(newDevice.bookmarks.get('remote-only'), link('remote-only'));
    assert.equal(newDevice.bookmarks.get('deleted'), undefined);
  });
}

test('disabled legacy Drive sync stays off until enabled', async t => {
  const { connection, drive } = mockDrive();
  const { root, device } = await setup(t, drive);
  const a = await device('a', [link('one')]);
  const mount = path.join(root, 'Google Drive');
  const state = { device: '87654321-4321-4321-4321-123456789abc', clock: 0, known: [], outgoing: [],
    directory: path.join(mount, 'ATOMIC Bookmarks'), enabled: false };
  a.preferences.set('bookmarkSync', state);
  await a.sync.run();
  assert.equal(connection.writes, 0);
  assert.equal(a.preferences.data.bookmarkSync, state);
  await a.sync.configure(true);
  assert.equal(connection.writes, 1);
  assert.equal(a.preferences.data.bookmarkSync.device, state.device);
});


test('standalone mode ignores existing sync preferences and saves bookmark edits locally', async t => {
  const { connection, drive } = mockDrive();
  const { device } = await setup(t, drive);
  const a = await device('a', [link('one')]);
  await a.sync.configure(true);
  const resumed = await device('a', undefined, false);
  resumed.sync.start();
  resumed.bookmarks.edit('one', 'Standalone edit');
  await resumed.sync.run();
  await assert.rejects(resumed.sync.configure(true), /Enable ATOMIC Desktop integration/);
  assert.equal(connection.writes, 1);
  const reopened = await device('a');
  assert.equal(reopened.bookmarks.get('one').title, 'Standalone edit');
  await reopened.sync.run();
  assert.equal(connection.writes, 2);
});
