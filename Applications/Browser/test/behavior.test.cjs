const assert = require('node:assert/strict');
const { mkdtempSync, rmSync, writeFileSync } = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { Blocker } = require('../src/blocker.cjs');
const { startBridge, callBrowser } = require('../src/mcp-bridge.cjs');
const { addressTarget, aiOrigin, launchUrls, siteKey } = require('../src/urls.cjs');
const { loadSiteStyles, findSiteStyle, siteStyleEnabled } = require('../src/site-styles.cjs');
const { Preferences } = require('../src/profile.cjs');
const { googleEntries } = require('../src/vault.cjs');
const { clipboardWriteAllowed } = require('../src/permissions.cjs');

test('the address bar searches without Google and preserves explicit web URLs', () => {
  assert.equal(addressTarget('atomic browser'), 'https://duckduckgo.com/?q=atomic+browser');
  assert.equal(addressTarget('example.org:443/docs'), 'https://example.org/docs');
  assert.equal(addressTarget('127.0.0.1:8080'), 'http://127.0.0.1:8080/');
  assert.equal(aiOrigin('http://example.org'), null);
  assert.equal(aiOrigin('https://127.0.0.1'), null);
  assert.equal(aiOrigin('https://alice@example.org'), null);
  assert.equal(aiOrigin('https://example.org/path'), 'https://example.org');
});

test('clipboard writes are allowed only for the active secure tab, never reads', () => {
  const active = { ai: false, tabIsActive: true, panelOpen: false };
  // Chromium asks for clipboard-sanitized-write for navigator.clipboard.writeText().
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'https://mail.google.com', active), true);
  assert.equal(clipboardWriteAllowed('clipboard-write', 'https://mail.google.com', active), true);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'http://localhost:8080/', active), true);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'http://127.0.0.1:8080/', active), true);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'http://[::1]:8080/', active), true);
  // Reads stay denied, so Chromium still refuses writes without a user gesture.
  assert.equal(clipboardWriteAllowed('clipboard-read', 'https://mail.google.com', active), false);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'http://example.org/', active), false);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'https://mail.google.com', { ...active, tabIsActive: false }), false);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'https://mail.google.com', { ...active, ai: true }), false);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'https://mail.google.com', { ...active, panelOpen: true }), false);
  assert.equal(clipboardWriteAllowed('clipboard-sanitized-write', 'not a url', active), false);
});

test('desktop launch accepts only HTTP and HTTPS links, not flags or other protocols', () => {
  assert.deepEqual(launchUrls([
    'electron', '.', '--ozone-platform=wayland', 'http://localhost:8080/path', 'https://example.org',
    'https://alice@example.org', 'file:///tmp/page.html', 'javascript:alert(1)', '--flag=https://example.net'
  ]), ['http://localhost:8080/path', 'https://example.org/']);
});

test('site styles match exact hosts and path boundaries, with independent settings', () => {
  const styles = loadSiteStyles();
  const builtIn = url => findSiteStyle(url, styles);
  const guardian = builtIn('https://www.theguardian.com/crosswords/quick/17666');
  assert.equal(guardian.id, 'guardian-crosswords');
  assert.ok(guardian.css.includes('--atomic-crossword-page'));
  assert.equal(builtIn('https://theguardian.com/crosswords/series/quick'), guardian);
  assert.equal(builtIn('https://www.theguardian.com/world'), null);
  assert.equal(builtIn('https://theguardian.com.example.org/crosswords/quick/17666'), null);

  const connections = builtIn('https://connectionsgame.org/');
  const strands = builtIn('https://strandsgame.net/');
  assert.ok(connections.css.includes('#grid .word.selected'));
  assert.ok(strands.css.includes('.matrix__cell.is-gray'));
  assert.equal(builtIn('https://www.connectionsgame.org/archive'), connections);
  assert.equal(builtIn('https://www.strandsgame.net/archive'), strands);
  assert.equal(builtIn('https://strandsgame.net.example.org/'), null);
  assert.equal(siteStyleEnabled(connections, {}), true);
  assert.equal(siteStyleEnabled(connections, { [connections.id]: false }), false);
  assert.equal(siteStyleEnabled(strands, { [connections.id]: false }), true);

  const reading = { id: 'example-reading', hosts: ['example.org'], pathPrefix: '/reading', css: 'article { color: red; }', enabledByDefault: false };
  const rules = [reading, guardian];
  assert.equal(findSiteStyle('https://example.org/reading?a=1', rules), reading);
  assert.equal(findSiteStyle('https://example.org/reading/chapter', rules), reading);
  assert.equal(findSiteStyle('https://example.org/reading-room', rules), null);
  assert.equal(siteStyleEnabled(reading, { 'guardian-crosswords': false }), false);
  assert.equal(siteStyleEnabled(guardian, { 'example-reading': true }), true);

  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-style-prefs-'));
  try {
    writeFileSync(path.join(directory, 'preferences.json'), JSON.stringify({ guardianCrosswordDark: false }));
    const preferences = new Preferences(directory);
    assert.equal(siteStyleEnabled(guardian, preferences.data.siteStyles), false);
    preferences.set('siteStyles', { ...preferences.data.siteStyles, 'example-reading': true });
    const reopened = new Preferences(directory);
    assert.equal(siteStyleEnabled(reading, reopened.data.siteStyles), true);
    assert.equal(siteStyleEnabled(guardian, reopened.data.siteStyles), false);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test('site-level shields apply across subdomains and preserve top-level navigation', () => {
  const preferences = { data: { filterMode: 'balanced', bypassedSites: [] },
    set(key, value) { this.data[key] = value; } };
  const blocker = new Blocker(preferences);
  const ad = { url: 'https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js', resourceType: 'script' };
  const site = 'https://books.news.example.co.uk/';
  assert.equal(siteKey(site), 'example.co.uk');
  assert.equal(blocker.match(ad, site), true);
  assert.equal(blocker.match({ ...ad, resourceType: 'mainFrame' }, site), false);
  assert.equal(blocker.match({ url: 'https://books.news.example.co.uk/assets/site.js', resourceType: 'script' }, site), false);
  blocker.toggle(site);
  assert.equal(blocker.match(ad, 'https://shop.example.co.uk/'), false);
  assert.equal(blocker.match(ad, 'https://another.co.uk/'), true);
  blocker.toggle(site);
  assert.equal(blocker.match(ad, site), true);
  const guardian = 'https://www.theguardian.com/crosswords/series/quick';
  assert.match(blocker.stylesheet(guardian), /:has\(~ header\):has\(\.top-banner-ad-container\)/);
  assert.doesNotMatch(blocker.stylesheet(site), /:has\(~ header\):has\(\.top-banner-ad-container\)/);
  blocker.toggle(guardian);
  assert.equal(blocker.stylesheet(guardian), '');
});

test('Google CSV imports quoted fields, exact HTTPS origins, and skips unsupported records', () => {
  const input = '\uFEFFname,url,username,password,note\r\nExample,https://site.example:443/a,"person, account","say ""hello""","two\nlines"\r\nUnsafe,http://site.example,none,nope,\r\n';
  assert.deepEqual(googleEntries(input), {
    entries: [{ origin: 'https://site.example', username: 'person, account', password: 'say "hello"' }],
    skipped: 1
  });
  assert.throws(() => googleEntries('url,username,password\nhttps://site.example,x,"broken'), /unterminated/);
});

test('the MCP bridge is opt-in and becomes unavailable after closing', async () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-test-'));
  const previous = process.env.ATOMIC_PROFILE;
  process.env.ATOMIC_PROFILE = directory;
  try {
    assert.throws(() => callBrowser('list_tabs', {}), /enable AI browsing/);
    const bridge = await startBridge(directory, (method, args) => ({ method, args }));
    try {
      assert.deepEqual(await callBrowser('read_page', { tabId: 3 }), { method: 'read_page', args: { tabId: 3 } });
    } finally {
      await bridge.close();
    }
    assert.throws(() => callBrowser('list_tabs', {}), /enable AI browsing/);
  } finally {
    if (previous === undefined) delete process.env.ATOMIC_PROFILE;
    else process.env.ATOMIC_PROFILE = previous;
    rmSync(directory, { recursive: true, force: true });
  }
});
