const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { runInNewContext } = require('node:vm');
const { Preferences } = require('../src/profile.cjs');
const { SiteRuleSync } = require('../src/site-rule-sync.cjs');
const { findSiteStyle, globalSiteStyles, readSharedRules, siteScripts } = require('../src/site-styles.cjs');

const reading = {
  id: 'reading', label: 'Reading width', hosts: ['example.org'],
  pathPrefix: '/reading', css: 'article { max-width: 70ch; }'
};
const registry = rules => JSON.stringify({ version: 1, rules });

test('two profiles load the same rule additions, updates and removals and keep the last valid file offline', async t => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-site-rules-'));
  t.after(() => fs.rm(directory, { recursive: true, force: true }));
  const cloud = await fs.mkdir(path.join(directory, 'cloud'), { recursive: true });
  const mercuryProfile = await fs.mkdir(path.join(directory, 'mercury'), { recursive: true });
  const silverProfile = await fs.mkdir(path.join(directory, 'silver'), { recursive: true });
  const open = profile => new SiteRuleSync(new Preferences(profile), profile);
  const mercury = open(mercuryProfile);
  const silver = open(silverProfile);
  const address = 'https://example.org/reading/chapter';

  await mercury.connect(cloud);
  const filename = mercury.state().filename;
  assert.deepEqual(JSON.parse(await fs.readFile(filename, 'utf8')), { version: 1, rules: [] });
  await fs.writeFile(filename, registry([reading]));
  await silver.connect(cloud);
  await mercury.refresh();
  assert.deepEqual(mercury.rules, silver.rules);
  assert.equal(findSiteStyle(address, silver.rules).css, reading.css);
  assert.equal(silver.state().rules.find(rule => rule.id === reading.id).source, 'Shared');
  assert.ok(silver.state().rules.some(rule => rule.id === 'guardian-masthead' && rule.type === 'CSS for ad blocking'));

  const replacement = {
    ...reading, id: 'guardian-crosswords', label: 'Shared crossword style',
    hosts: ['www.theguardian.com'], pathPrefix: '/crosswords', css: ':root { color-scheme: dark; }'
  };
  await fs.writeFile(filename, registry([replacement]));
  await Promise.all([mercury.refresh(), silver.refresh()]);
  assert.deepEqual(mercury.rules, silver.rules);
  assert.equal(findSiteStyle(address, silver.rules), null);
  const crossword = 'https://www.theguardian.com/crosswords/quick';
  assert.equal(findSiteStyle(crossword, silver.rules).css, replacement.css);
  assert.equal(silver.rules.filter(rule => rule.id === replacement.id).length, 1);

  await fs.writeFile(filename, '{');
  const reopened = open(silverProfile);
  await reopened.refresh();
  assert.match(reopened.state().status, /valid JSON/);
  assert.equal(findSiteStyle(crossword, reopened.rules).source, 'Shared');
  await fs.rm(filename);
  await reopened.refresh();
  assert.match(reopened.state().status, /Waiting for the shared rule file/);
  assert.equal(findSiteStyle(crossword, reopened.rules).source, 'Shared');

  await fs.writeFile(filename, registry([]));
  await reopened.refresh();
  assert.equal(findSiteStyle(crossword, reopened.rules).source, 'Bundled');
  mercury.disconnect();
  assert.equal(mercury.state().filename, '');
  assert.equal(findSiteStyle(crossword, mercury.rules).source, 'Bundled');
});

test('site scripts are syntax checked and scoped to exact HTTPS hosts and path segments', () => {
  const entry = {
    id: 'reader-script', label: 'Reader marker', hosts: reading.hosts,
    pathPrefix: reading.pathPrefix, js: 'window.readerMarker = true;'
  };
  assert.throws(() => readSharedRules(registry([{ ...entry, js: 'const = false' }])), /syntax/);
  assert.throws(() => readSharedRules(registry([entry, entry])), /rule 2/);
  const rules = readSharedRules(registry([entry]));
  for (const url of [
    'https://example.org/reading-room', 'http://example.org/reading',
    'https://sub.example.org/reading', 'atomic://ui/index.html'
  ]) assert.deepEqual(siteScripts(url, rules), [], url);

  const script = siteScripts('https://example.org/reading/a?view=compact', rules)[0];
  const window = {};
  runInNewContext(script.code, { window, location: new URL('https://different.example.org/reading/a') });
  runInNewContext(script.code, { window, location: new URL('https://example.org:8443/reading/a') });
  runInNewContext(script.code, { window, location: new URL('https://example.org/reading-room') });
  assert.equal(window.readerMarker, undefined);
  runInNewContext(script.code, { window, location: new URL('https://example.org/reading/b') });
  assert.equal(window.readerMarker, true);
});

test('edits preserve bundled code, sync CSS and JavaScript, and detect a stale editor', async t => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'atomic-edit-rules-'));
  t.after(() => fs.rm(directory, { recursive: true, force: true }));
  const cloud = await fs.mkdir(path.join(directory, 'cloud'), { recursive: true });
  const mercuryProfile = await fs.mkdir(path.join(directory, 'mercury'), { recursive: true });
  const silverProfile = await fs.mkdir(path.join(directory, 'silver'), { recursive: true });
  const open = profile => new SiteRuleSync(new Preferences(profile), profile);
  const mercury = open(mercuryProfile);
  const silver = open(silverProfile);
  const edit = (store, id, values) => {
    const { filename, rule } = store.details(id);
    return store.save({ filename, original: rule, values });
  };

  const bundledId = 'guardian-crosswords';
  const bundled = mercury.details(bundledId).rule;
  assert.match(bundled.css, /--atomic-crossword-page/);
  const code = 'document.documentElement.dataset.reader = "on";';
  const override = { label: bundled.label, hosts: bundled.hosts, pathPrefix: bundled.pathPrefix,
    css: 'article { color: white; }', js: code };
  await edit(mercury, bundledId, override);
  assert.equal(open(mercuryProfile).details(bundledId).rule.js, code);
  await mercury.connect(cloud);
  await silver.connect(cloud);
  assert.equal(silver.details(bundledId).rule.css, override.css);
  assert.equal(silver.details(bundledId).rule.js, code);

  const stale = silver.details(bundledId);
  await edit(mercury, bundledId, { ...override, js: 'document.title = "Crosswords";' });
  await assert.rejects(silver.save({ filename: stale.filename, original: stale.rule, values: override }), /changed/);

  await edit(silver, bundledId, null);
  await mercury.refresh();
  assert.equal(mercury.details(bundledId).rule.css, bundled.css);
  assert.match(mercury.details('guardian-masthead').rule.css, /display: none !important/);
  silver.disconnect();
  assert.equal(silver.details(bundledId).rule.source, 'Bundled');
  mercury.disconnect();
  assert.equal(mercury.details(bundledId).rule.source, 'Local');
});

test('an all-websites rule can layer CSS alongside a specific rule and run both scripts', () => {
  const global = {
    id: 'global', label: 'Every site', hosts: ['*'], css: 'google.ad { display: none; }',
    js: 'document.documentElement.dataset.global = "true";'
  };
  const specific = { ...reading, js: 'document.documentElement.dataset.reading = "true";' };
  const rules = readSharedRules(registry([global, specific]));
  const address = 'https://example.org/reading/chapter';
  assert.deepEqual(globalSiteStyles(address, rules), [global.css]);
  assert.deepEqual(globalSiteStyles('https://elsewhere.test/', rules), [global.css]);
  assert.deepEqual(globalSiteStyles('atomic://ui/index.html', rules), []);
  assert.equal(findSiteStyle(address, rules).css, reading.css);
  assert.equal(findSiteStyle('https://elsewhere.test/', rules), null);
  assert.deepEqual(siteScripts(address, rules).map(script => script.id), [global.id, reading.id]);
  assert.deepEqual(siteScripts('https://elsewhere.test/', rules).map(script => script.id), [global.id]);
  assert.deepEqual(siteScripts('http://elsewhere.test/', rules), []);
});
