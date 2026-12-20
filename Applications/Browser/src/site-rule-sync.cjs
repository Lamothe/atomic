const { readFileSync } = require('node:fs');
const { readFile, stat, writeFile } = require('node:fs/promises');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { loadSiteStyles, readSharedRules, siteStyleEnabled } = require('./site-styles.cjs');

const registryName = 'atomic-site-rules.json';
const sizeLimit = 2 * 1024 * 1024;
const emptyRegistry = '{\n  "version": 1,\n  "rules": []\n}\n';
const syncInterval = 30_000;

class SiteRuleSync {
  constructor(preferences, profile) {
    this.preferences = preferences;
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
    if (!filename) return { rules: [], status: '' };
    const source = { filename, rules: [], status: 'Waiting for the shared rule file.' };
    try {
      const cache = JSON.parse(readFileSync(this.cacheFile, 'utf8'));
      if (cache.filename === filename) {
        source.rules = readSharedRules(cache.contents);
        source.contents = cache.contents;
      }
    } catch {
      // A missing or invalid cache leaves the bundled rules available.
    }
    return source;
  }

  updateRules() {
    const shared = this.source.rules;
    const replaced = new Set(shared.map(rule => rule.id));
    this.rules = [...shared, ...this.bundled.filter(rule => !replaced.has(rule.id))];
    this.onChange(true);
  }

  state() {
    const { filename, status } = this.source;
    return {
      filename: filename || '', status,
      rules: this.rules.map(rule => ({
        id: rule.id, label: rule.label, hosts: rule.hosts, pathPrefix: rule.pathPrefix, source: rule.source,
        type: rule.js !== undefined ? 'JavaScript' : rule.cosmeticSelector !== undefined ? 'CSS for ad blocking' : 'CSS',
        enabled: rule.css !== undefined ? siteStyleEnabled(rule, this.preferences.data.siteStyles) : rule.enabledByDefault
      }))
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
    try {
      await writeFile(filename, emptyRegistry, { flag: 'wx', mode: 0o600 });
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
    }
    if (this.source.filename !== filename) {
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
    if (!source.filename) return;
    if (source.pending) return source.pending;
    source.pending = this.readSource(source);
    try {
      await source.pending;
    } finally {
      source.pending = null;
    }
  }

  async readSource(source) {
    let status;
    let changed = false;
    try {
      const info = await stat(source.filename);
      if (!info.isFile() || info.size > sizeLimit) throw new Error('Use a regular JSON file under 2 MB.');
      const contents = await readFile(source.filename, 'utf8');
      if (this.source !== source) return;
      if (Buffer.byteLength(contents) > sizeLimit) throw new Error('Use a rule file under 2 MB.');
      if (contents !== source.contents) {
        const rules = readSharedRules(contents);
        privateWrite(this.cacheFile, JSON.stringify({ filename: source.filename, contents }));
        source.contents = contents;
        source.rules = rules;
        changed = true;
      }
      status = 'Shared rule file loaded.';
    } catch (error) {
      if (error.code === 'ENOENT' || error.code === 'ENOTCONN') {
        status = 'Waiting for the shared rule file. Showing the last loaded rules.';
      } else {
        status = 'Showing the last loaded rules. ' + (error.code ? 'Check access to the shared file.' : error.message);
      }
    }
    if (this.source !== source) return;
    const statusChanged = source.status !== status;
    source.status = status;
    if (changed) this.updateRules();
    else if (statusChanged) this.onChange(false);
  }
}

module.exports = { SiteRuleSync };
