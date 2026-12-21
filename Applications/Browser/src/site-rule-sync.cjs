const { randomUUID } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { readFile, stat, writeFile } = require('node:fs/promises');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { loadSiteStyles, readSharedRules, siteStyleEnabled, matchesSiteRule } = require('./site-styles.cjs');

const registryName = 'atomic-site-rules.json';
const sizeLimit = 2 * 1024 * 1024;
const emptyRegistry = '{\n  "version": 1,\n  "rules": []\n}\n';
const syncInterval = 30_000;

async function readRegistry(filename, fallback) {
  try {
    const info = await stat(filename);
    if (!info.isFile() || info.size > sizeLimit) throw new Error('Use a regular JSON file under 2 MB.');
    const contents = await readFile(filename, 'utf8');
    if (Buffer.byteLength(contents) > sizeLimit) throw new Error('Use a rule file under 2 MB.');
    return contents;
  } catch (error) {
    if (error.code === 'ENOENT' && fallback !== undefined) return fallback;
    throw error;
  }
}

class SiteRuleSync {
  constructor(preferences, profile) {
    this.preferences = preferences;
    this.localFile = path.join(profile, registryName);
    this.cacheFile = path.join(profile, 'site-rules-cache.json');
    this.onChange = () => {};
    try {
      this.bundled = loadSiteStyles();
    } catch (error) {
      console.error('Could not load bundled site rules:', error.message);
      this.bundled = [];
    }
    this.source = this.openSource(preferences.data.siteRulesFile);
    this.updateRules();
  }

  openSource(filename) {
    const shared = Boolean(filename);
    const source = {
      filename: filename || this.localFile, shared, rules: [],
      status: shared ? 'Waiting for the shared rule file.' : ''
    };
    try {
      let contents;
      if (shared) {
        const cache = JSON.parse(readFileSync(this.cacheFile, 'utf8'));
        if (cache.filename !== filename) return source;
        contents = cache.contents;
      } else {
        contents = readFileSync(this.localFile, 'utf8');
      }
      source.rules = readSharedRules(contents, shared ? 'Shared' : 'Local');
      source.contents = contents;
    } catch (error) {
      if (!shared && error.code !== 'ENOENT') source.status = 'Could not load local rules. ' + error.message;
    }
    return source;
  }

  effectiveRules(custom) {
    const replaced = new Set(custom.map(rule => rule.id));
    return [...custom, ...this.bundled.filter(rule => !replaced.has(rule.id))];
  }

  updateRules() {
    this.rules = this.effectiveRules(this.source.rules);
    this.onChange(true);
  }

  state(url) {
    const { filename, shared, status } = this.source;
    return {
      filename: shared ? filename : '', status, currentHost: url?.hostname || '',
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
    return {
      rule, filename: this.source.filename,
      replacesBundled: this.bundled.some(entry => entry.id === id)
    };
  }

  start(onChange) {
    this.onChange = onChange;
    this.timer = setInterval(() => void this.refresh(), syncInterval);
    this.timer.unref();
    void this.refresh();
  }

  stop() {
    clearInterval(this.timer);
  }

  async connect(folder) {
    const filename = path.join(folder, registryName);
    const local = this.source.shared ? this.openSource() : this.source;
    try {
      await writeFile(filename, local.contents || emptyRegistry, { flag: 'wx', mode: 0o600 });
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
    }
    if (this.source.filename !== filename || !this.source.shared) {
      this.preferences.set('siteRulesFile', filename);
      this.source = this.openSource(filename);
      this.updateRules();
    }
    await this.refresh();
  }

  disconnect() {
    this.preferences.set('siteRulesFile', null);
    this.source = this.openSource();
    this.updateRules();
  }

  async reload() {
    this.bundled = loadSiteStyles();
    this.updateRules();
    await this.refresh();
    return true;
  }

  async refresh() {
    const source = this.source;
    if (this.saving) return;
    if (source.pending) return source.pending;
    source.pending = this.readSource(source);
    try {
      await source.pending;
    } finally {
      source.pending = null;
    }
  }

  useContents(source, contents, rules) {
    if (source.shared) {
      try {
        privateWrite(this.cacheFile, JSON.stringify({ filename: source.filename, contents }));
      } catch (error) {
        console.warn('Could not cache the shared site rules:', error.message);
      }
    }
    source.contents = contents;
    source.rules = rules;
    source.status = source.shared ? 'Shared rule file loaded.' : '';
    this.updateRules();
  }

  async readSource(source) {
    let status = source.shared ? 'Shared rule file loaded.' : '';
    try {
      const contents = await readRegistry(source.filename, source.shared ? undefined : emptyRegistry);
      if (this.source !== source) return;
      if (contents !== source.contents) {
        const rules = readSharedRules(contents, source.shared ? 'Shared' : 'Local');
        this.useContents(source, contents, rules);
        return;
      }
    } catch (error) {
      status = source.shared && ['ENOENT', 'ENOTCONN'].includes(error.code)
        ? 'Waiting for the shared rule file. Showing the last loaded rules.'
        : 'Showing the last loaded rules. ' + (error.code ? 'Check access to the rule file.' : error.message);
    }
    if (this.source !== source || source.status === status) return;
    source.status = status;
    this.onChange(false);
  }

  async save({ filename, original, values }) {
    const source = this.source;
    if (this.saving) throw new Error('A site rule is already being saved.');
    if (filename !== source.filename) throw new Error('The rules folder changed. Reopen the editor.');
    this.saving = true;
    try {
      await source.pending;
      const contents = await readRegistry(filename, source.shared ? undefined : emptyRegistry);
      if (this.source !== source) throw new Error('The rules folder changed. Reopen the editor.');
      const label = source.shared ? 'Shared' : 'Local';
      const custom = readSharedRules(contents, label);
      const id = original?.id || randomUUID();
      const current = this.effectiveRules(custom).find(rule => rule.id === id) || null;
      if (JSON.stringify(current) !== JSON.stringify(original)) {
        this.useContents(source, contents, custom);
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
      if (Buffer.byteLength(updated) > sizeLimit) throw new Error('The rule file would exceed 2 MB.');
      const rules = readSharedRules(updated, label);
      privateWrite(filename, updated);
      this.useContents(source, updated, rules);
      return true;
    } finally {
      this.saving = false;
    }
  }
}

module.exports = { SiteRuleSync };
