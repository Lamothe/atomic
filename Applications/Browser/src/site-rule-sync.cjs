const { randomUUID } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { readFile, stat } = require('node:fs/promises');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { loadSiteStyles, readSharedRules, siteStyleEnabled, matchesSiteRule } = require('./site-styles.cjs');

const registryName = 'atomic-site-rules.json';
const sizeLimit = 2 * 1024 * 1024;
const emptyRegistry = '{\n  "version": 1,\n  "rules": []\n}\n';
const syncInterval = 30_000;

function rulesFrom(contents, label = 'Local') {
  if (Buffer.byteLength(contents) > sizeLimit) throw new Error('Use a rule file under 2 MB.');
  return readSharedRules(contents, label);
}

function mergeImported(incoming, local) {
  rulesFrom(incoming);
  const registry = JSON.parse(incoming);
  const ids = new Set(registry.rules.map(rule => rule.id));
  registry.rules.push(...JSON.parse(local).rules.filter(rule => !ids.has(rule.id)));
  const contents = JSON.stringify(registry, null, 2) + '\n';
  rulesFrom(contents);
  return contents;
}

function reconcileRules(base, local, remote) {
  const maps = [base, local, remote].map(contents =>
    new Map(JSON.parse(contents).rules.map(rule => [rule.id, rule])));
  const [before, here, there] = maps;
  const rules = [];
  let conflict = false;
  // Keep remote order, followed by additions unique to this profile.
  for (const id of new Set([...there.keys(), ...here.keys(), ...before.keys()])) {
    const [old, ours, theirs] = maps.map(map => map.get(id));
    const localChange = JSON.stringify(ours) !== JSON.stringify(old);
    const remoteChange = JSON.stringify(theirs) !== JSON.stringify(old);
    if (localChange && remoteChange && JSON.stringify(ours) !== JSON.stringify(theirs)) conflict = true;
    const selected = localChange && !remoteChange ? ours : theirs;
    if (selected) rules.push(selected);
  }
  const registry = JSON.parse(remote);
  const contents = JSON.stringify(registry.rules) === JSON.stringify(rules) ? remote :
    JSON.stringify({ ...registry, rules }, null, 2) + '\n';
  rulesFrom(contents);
  return { contents, conflict };
}

class SiteRuleSync {
  constructor(preferences, profile, drive = null) {
    this.preferences = preferences;
    this.drive = drive;
    this.localFile = path.join(profile, registryName);
    this.baselineFile = path.join(profile, 'site-rules-synced.json');
    this.onChange = () => {};
    this.contents = emptyRegistry;
    this.status = '';
    try {
      this.bundled = loadSiteStyles();
    } catch (error) {
      console.error('Could not load bundled site rules:', error.message);
      this.bundled = [];
    }
    try {
      const contents = readFileSync(this.localFile, 'utf8');
      rulesFrom(contents);
      this.contents = contents;
    } catch (error) {
      if (error.code !== 'ENOENT') this.status = 'Could not load local rules. ' + error.message;
    }
    this.migrateCache(profile);
    this.baseline = emptyRegistry;
    this.remoteExists = false;
    try {
      const { folder, contents, remoteExists } = JSON.parse(readFileSync(this.baselineFile, 'utf8'));
      if (this.connection?.folder === folder) {
        rulesFrom(contents);
        this.baseline = contents;
        this.remoteExists = remoteExists === true;
      }
    } catch { /* No reliable common baseline on first sync. Merge rather than discarding local rules. */ }
    this.updateRules();
  }

  get connection() { return this.preferences.data.siteRulesDrive; }
  get connected() { return Boolean(this.drive && this.connection); }

  migrateCache(profile) {
    const filename = this.preferences.data.siteRulesFile;
    if (!filename) return;
    let contents;
    try {
      const cache = JSON.parse(readFileSync(path.join(profile, 'site-rules-cache.json'), 'utf8'));
      if (cache.filename !== filename) throw new Error('The cached rules belong to another file.');
      // Keep the active shared versions, plus rules that were only in the local profile.
      contents = mergeImported(cache.contents, this.contents);
    } catch {
      this.status = 'No usable shared rule cache. Import the old rule file to recover its rules.';
    }
    if (contents !== undefined) this.store(contents);
    this.preferences.set('siteRulesFile', null);
  }

  effectiveRules(custom) {
    const replaced = new Set(custom.map(rule => rule.id));
    return [...custom, ...this.bundled.filter(rule => !replaced.has(rule.id))];
  }

  updateRules() {
    this.rules = this.effectiveRules(rulesFrom(this.contents, this.connected ? 'Shared' : 'Local'));
    this.onChange(true);
  }

  state(url) {
    return {
      status: this.status,
      currentHost: url?.hostname || '',
      rules: this.rules.map(rule => ({
        id: rule.id, label: rule.label, hosts: rule.hosts, pathPrefix: rule.pathPrefix, source: rule.source,
        type: rule.whileBlocking ? 'CSS for ad blocking' + (rule.js ? ' + JavaScript' : '') :
          [rule.css && 'CSS', rule.js && 'JavaScript'].filter(Boolean).join(' + '),
        enabled: rule.enabledByDefault, matches: matchesSiteRule(url, rule),
        styleOff: rule.css && !rule.whileBlocking && rule.hosts[0] !== '*' &&
          rule.enabledByDefault && !siteStyleEnabled(rule, this.preferences.data.siteStyles)
      }))
    };
  }

  details(id) {
    const rule = id ? this.rules.find(entry => entry.id === id) : null;
    if (id && !rule) throw new Error('This rule no longer exists.');
    return { rule, source: this.connection?.folder && this.connected ? this.connection.folder : 'local',
      replacesBundled: this.bundled.some(entry => entry.id === id) };
  }

  start(onChange) {
    this.onChange = onChange;
    if (!this.drive) return;
    this.timer = setInterval(() => void this.refresh(), syncInterval);
    this.timer.unref();
    void this.refresh();
  }

  stop() { clearInterval(this.timer); }

  async update(action) {
    if (this.saving) throw new Error('Wait for the current site rule operation to finish.');
    this.saving = true;
    try {
      await this.pending;
      return await action();
    } finally {
      this.saving = false;
    }
  }

  importRules(filename) {
    return this.update(async () => {
      const info = await stat(filename);
      if (!info.isFile() || info.size > sizeLimit) throw new Error('Use a regular JSON file under 2 MB.');
      this.store(mergeImported(await readFile(filename, 'utf8'), this.contents));
      this.updateRules();
    });
  }

  async reload() {
    this.bundled = loadSiteStyles();
    if (!this.drive) {
      try {
        const contents = await readFile(this.localFile, 'utf8');
        rulesFrom(contents);
        this.contents = contents;
        this.status = '';
      } catch (error) {
        if (error.code !== 'ENOENT') this.status = 'Could not reload local rules. ' + error.message;
      }
    }
    this.updateRules();
    await this.refresh();
    return true;
  }

  async refresh() {
    if (!this.drive || this.saving) return;
    if (this.pending) return this.pending;
    this.pending = this.readDrive();
    try { await this.pending; } finally { this.pending = null; }
  }

  async readDrive() {
    try {
      const snapshot = await this.drive.readRules(this.connection?.folder);
      if (snapshot.contents === null && this.remoteExists) throw new Error('The shared rule file is missing. Keeping the local rules.');
      const remote = snapshot.contents ?? emptyRegistry;
      rulesFrom(remote);
      const { contents, conflict } = reconcileRules(this.baseline, this.contents, remote);
      if (contents !== remote) await this.drive.writeRules(snapshot, contents);
      const remoteExists = snapshot.contents !== null || contents !== remote;
      if (conflict) {
        privateWrite(path.join(path.dirname(this.localFile), `site-rules-before-sync-${randomUUID()}.json`), this.contents);
      }
      const connected = this.connected;
      const changed = contents !== this.contents;
      if (changed) this.store(contents);
      if (this.baseline !== contents || this.remoteExists !== remoteExists || !connected) {
        if (this.connection?.folder !== snapshot.folder || this.connection.localEdits) {
          this.preferences.set('siteRulesDrive', { folder: snapshot.folder });
        }
        privateWrite(this.baselineFile, JSON.stringify({ folder: snapshot.folder, contents, remoteExists }));
        this.baseline = contents;
        this.remoteExists = remoteExists;
      }
      this.status = conflict ? 'Conflicting site rules were kept from Desktop. Your previous local rules were backed up.' : '';
      if (changed || !connected) {
        this.updateRules();
        return;
      }
    } catch (error) {
      this.status = 'Site customisation: ' + error.message;
    }
    this.onChange(false);
  }

  store(contents) {
    privateWrite(this.localFile, contents);
    this.contents = contents;
  }

  save({ source, original, values }) {
    return this.update(() => {
      if (source !== this.details().source) throw new Error('The rule source changed. Reopen the editor.');
      const contents = this.contents;
      const custom = rulesFrom(contents, this.connected ? 'Shared' : 'Local');
      const id = original?.id || randomUUID();
      const current = this.effectiveRules(custom).find(rule => rule.id === id) || null;
      if (JSON.stringify(current) !== JSON.stringify(original)) {
        this.store(contents);
        this.updateRules();
        throw new Error('This rule changed. Reopen the editor to load the latest version.');
      }
      const registry = JSON.parse(contents);
      const index = registry.rules.findIndex(rule => rule.id === id);
      if (values) {
        const entry = { ...values, id };
        if (index < 0) registry.rules.unshift(entry);
        else registry.rules[index] = entry;
      } else if (index >= 0) {
        registry.rules.splice(index, 1);
      } else {
        throw new Error('Only saved customisations can be removed.');
      }
      const updated = JSON.stringify(registry, null, 2) + '\n';
      rulesFrom(updated);
      this.store(updated);
      this.updateRules();
      return true;
    });
  }
}

module.exports = { SiteRuleSync };
