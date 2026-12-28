const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { Bookmarks, stageChromeBookmarks, applyStagedChromeBookmarks } = require('../src/bookmarks.cjs');
const { Preferences } = require('../src/profile.cjs');

test('folder trails follow nested folders and reject missing folders and links', () => {
  const bookmarks = new Bookmarks({ data: { bookmarks: [
    { id: 'outer', title: 'Outer', children: [
      { id: 'inner', title: 'Inner', children: [] },
      { id: 'link', title: 'Link', url: 'https://example.org/' }
    ] }
  ] } });
  assert.deepEqual(bookmarks.folderTrail(null), []);
  assert.deepEqual(bookmarks.folderTrail('inner').map(item => item.id), ['outer', 'inner']);
  assert.equal(bookmarks.folderTrail('link'), null);
  assert.equal(bookmarks.folderTrail('missing'), null);
});

test('moving, editing, and deleting bookmarks retain item identity and order on disk', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-bookmark-edits-'));
  try {
    const preferences = new Preferences(directory);
    const link = { id: 'one', title: 'Original', url: 'https://example.org/' };
    preferences.set('bookmarks', [link, { ...link, id: 'two' }, {
      id: 'folder', title: 'Folder', children: [{ id: 'nested', title: 'Nested', children: [] }]
    }]);
    const bookmarks = new Bookmarks(preferences);
    const ids = items => items.map(item => item.id);
    bookmarks.move('two', null, 'one');
    assert.deepEqual(ids(bookmarks.items), ['two', 'one', 'folder']);
    bookmarks.move('two', null, null);
    assert.deepEqual(ids(bookmarks.items), ['one', 'folder', 'two']);
    bookmarks.move('two', 'folder', 'nested');
    assert.deepEqual(ids(bookmarks.items[1].children), ['two', 'nested']);
    assert.throws(() => bookmarks.move('folder', 'nested'), /outside the item/);
    assert.throws(() => bookmarks.move('one', 'folder', 'unknown'), /position/);
    assert.throws(() => bookmarks.edit('two', 'Invalid', 'javascript:alert(1)'), /HTTP or HTTPS/);
    assert.throws(() => bookmarks.edit('folder', 'Invalid', 'https://example.com'), /Folders/);
    assert.equal(bookmarks.items[1].children[0].title, 'Original');
    assert.equal(bookmarks.edit('two', ' Renamed ', ' https://example.com/new '), true);
    assert.equal(bookmarks.has(link.url), true);
    bookmarks.move('two', null, 'one');
    bookmarks.remove('one');
    assert.equal(bookmarks.has(link.url), false);
    bookmarks.remove('folder');
    const reopened = new Bookmarks(new Preferences(directory));
    assert.deepEqual(reopened.items, [{ id: 'two', title: 'Renamed', url: 'https://example.com/new' }]);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test('Chrome imports the bar at the top level, preserving its folders and repeated links', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-bookmarks-'));
  try {
    const prefs = new Preferences(directory);
    prefs.set('bookmarks', [{ title: 'Original', url: 'https://original.example/' }]);
    const chromeFile = path.join(directory, 'Bookmarks');
    const link = { type: 'url', name: 'Shared link', url: 'https://example.org/' };
    writeFileSync(chromeFile, JSON.stringify({ roots: { bookmark_bar: {
      type: 'folder', name: 'Bookmarks bar', children: [
        { type: 'folder', name: 'Reading', children: [link, link] },
        { type: 'url', name: 'Chrome settings', url: 'chrome://settings/' }
      ]
    }, other: { type: 'folder', name: 'Other bookmarks', children: [
      { type: 'url', name: 'Other', url: 'https://other.example/' }
    ] } } }));
    const bookmarks = new Bookmarks(prefs);
    assert.equal(bookmarks.has('https://original.example'), true);
    assert.deepEqual(bookmarks.importChrome([chromeFile]), {
      imported: 2, total: 2, skipped: 1, unavailable: 0
    });

    const [original, reading] = bookmarks.items;
    assert.equal(reading.title, 'Reading');
    assert.equal(bookmarks.has('https://other.example/'), false);
    assert.deepEqual(reading.children.map(item => item.url), ['https://example.org/', 'https://example.org/']);
    assert.throws(() => bookmarks.move(reading.id, reading.id), /outside the item/);
    const local = bookmarks.createFolder(null, 'Work');
    bookmarks.move(original.id, local);
    bookmarks.move(reading.children[0].id, local);

    const reopened = new Bookmarks(new Preferences(directory));
    assert.equal(reopened.importChrome([chromeFile]).imported, 0);
    assert.equal(reopened.items.find(item => item.title === 'Work').children.length, 2);
    assert.equal(reopened.items[0].children.length, 1);
    assert.equal(reopened.has('https://example.org/'), true);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test('a legacy Chrome import promotes the bar and archives excluded copies without discarding personal additions', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-bookmarks-bar-'));
  try {
    const chromeFile = path.join(directory, 'Bookmarks');
    const saved = { type: 'url', guid: 'link-guid', name: 'Chrome title', url: 'https://bar.example/' };
    writeFileSync(chromeFile, JSON.stringify({ roots: {
      bookmark_bar: { type: 'folder', guid: 'bar-guid', name: 'Bookmarks bar', children: [saved] },
      other: { type: 'folder', guid: 'other-guid', name: 'Other bookmarks', children: [] }
    } }));
    const id = guid => 'chrome-' + createHash('sha256').update(chromeFile + '\0guid:' + guid).digest('hex').slice(0, 32);
    const prefs = new Preferences(directory);
    prefs.set('bookmarks', [{ id: 'keep', title: 'Original', url: 'https://local.example/' }, {
      id: 'chrome-bookmarks', title: 'Chrome bookmarks', children: [
        { id: id('bar-guid'), title: 'Bookmarks bar', children: [{ id: id('link-guid'), title: 'Edited title', url: saved.url }] },
        { id: id('other-guid'), title: 'Other bookmarks', children: [
          { id: id('excluded-guid'), title: 'Excluded', url: 'https://excluded.example/' },
          { id: 'manual', title: 'Added in ATOMIC', url: 'https://manual.example/' }
        ] }
      ]
    }]);

    const bookmarks = new Bookmarks(prefs);
    assert.equal(bookmarks.importChrome([chromeFile]).imported, 0);
    assert.deepEqual(bookmarks.items.map(item => item.title), ['Original', 'Edited title', 'Added in ATOMIC']);
    const archive = JSON.parse(readFileSync(path.join(directory, 'chrome-bookmarks-before-bar-only.json'), 'utf8'));
    assert.equal(archive.children[1].children[0].title, 'Excluded');
    assert.equal(bookmarks.importChrome([chromeFile]).imported, 0);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test('a staged import is consumed once without replacing bookmarks saved before the next launch', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-staged-bookmarks-'));
  try {
    const chromeFile = path.join(directory, 'Bookmarks');
    writeFileSync(chromeFile, JSON.stringify({ roots: { bookmark_bar: {
      type: 'folder', name: 'Bookmarks bar', children: [{ type: 'url', name: 'Chrome', url: 'https://chrome.example/' }]
    } } }));
    assert.equal(stageChromeBookmarks(directory, [chromeFile]).nextLaunch, true);
    const running = new Bookmarks(new Preferences(directory));
    assert.deepEqual(running.items, []);
    running.toggle('https://local.example/', 'Local');

    const reopened = new Bookmarks(new Preferences(directory));
    applyStagedChromeBookmarks(directory, reopened);
    assert.equal(reopened.has('https://chrome.example/'), true);
    assert.equal(reopened.has('https://local.example/'), true);
    assert.ok(!readdirSync(directory).some(name => name.startsWith('pending-chrome-bookmarks-')));
    reopened.toggle('https://chrome.example/', 'Chrome');
    applyStagedChromeBookmarks(directory, reopened);
    assert.equal(reopened.has('https://chrome.example/'), false);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});
