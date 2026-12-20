const { readFileSync } = require('node:fs');
const path = require('node:path');
const { FiltersEngine, Request } = require('@ghostery/adblocker');
const { getDomain } = require('tldts-experimental');
const { siteKey, webUrl } = require('./urls.cjs');
const { privateWrite } = require('./profile.cjs');
const { loadSiteStyles, siteCosmeticStyles } = require('./site-styles.cjs');

const listLimit = 8 * 1024 * 1024;

class Blocker {
  constructor(preferences, profile, bundledSiteRules = loadSiteStyles()) {
    this.preferences = preferences;
    this.filename = profile && path.join(profile, 'content-filters.json');
    const read = name => readFileSync(path.join(__dirname, '..', 'resources', 'filters', name), 'utf8');
    this.bundledSiteRules = bundledSiteRules;
    this.compile(read('easylist.txt'), read('easyprivacy.txt'));
    if (!this.filename) return;
    try {
      const cached = JSON.parse(readFileSync(this.filename, 'utf8'));
      this.compile(cached.ads, cached.privacy);
    } catch {
      // Always keep a working set of bundled filters.
    }
  }

  compile(ads, privacy) {
    const engine = FiltersEngine.parse(ads);
    const balanced = FiltersEngine.parse([ads, privacy].join('\n'));
    this.ads = engine;
    this.balanced = balanced;
    this.lastModified = /^! Last modified: (.*)$/m.exec(ads)?.[1] || '';
  }

  async update() {
    if (this.updating) throw new Error('A filter update is already in progress.');
    this.updating = true;
    try {
      const [ads, privacy] = await Promise.all([
        fetchList('easylist', 'EasyList'),
        fetchList('easyprivacy', 'EasyPrivacy')
      ]);
      privateWrite(this.filename, JSON.stringify({ ads, privacy }));
      this.compile(ads, privacy);
    } finally {
      this.updating = false;
    }
  }

  get engine() {
    return this.preferences.data.filterMode === 'ads' ? this.ads : this.balanced;
  }

  enabled(url) {
    const key = siteKey(url);
    return Boolean(key) && !this.preferences.data.bypassedSites.includes(key);
  }

  toggle(url) {
    const key = siteKey(url);
    if (!key) return;
    const sites = new Set(this.preferences.data.bypassedSites);
    if (sites.has(key)) sites.delete(key);
    else sites.add(key);
    this.preferences.set('bypassedSites', [...sites].sort());
  }

  match(details, topUrl) {
    if (details.resourceType === 'mainFrame' || !this.enabled(topUrl) || !webUrl(details.url)) return false;
    const request = Request.fromRawDetails({
      url: details.url,
      sourceUrl: details.frame?.url && webUrl(details.frame.url) ? details.frame.url : topUrl,
      type: details.resourceType === 'ping' ? 'ping' : details.resourceType
    });
    const result = this.engine.match(request);
    // Only cancel a match with no redirect. Some filter-list redirects use
    // replacement resources that this integration deliberately doesn't inject.
    return result.match && !result.redirect;
  }

  stylesheet(input, siteRules = this.bundledSiteRules) {
    const url = webUrl(input);
    if (!url || !this.enabled(url.href)) return '';
    const hostname = url.hostname;
    const domain = getDomain(hostname, { allowPrivateDomains: true }) || hostname;
    const styles = this.engine.getCosmeticsFilters({
      url: url.href,
      hostname,
      domain,
      getBaseRules: false,
      getInjectionRules: false,
      getRulesFromHostname: true,
      getRulesFromDOM: false,
      getExtendedRules: false
    }).styles;
    const custom = siteCosmeticStyles(hostname, siteRules);
    return [styles, custom].filter(Boolean).join('\n');
  }
}

async function fetchList(name, title) {
  const response = await fetch(`https://easylist.to/easylist/${name}.txt`, {
    redirect: 'error', signal: AbortSignal.timeout(15_000)
  });
  if (!response.ok || !response.body) throw new Error(`Unable to download ${title}.`);
  const chunks = [];
  let size = 0;
  for await (const chunk of response.body) {
    size += chunk.length;
    if (size > listLimit) throw new Error(`${title} exceeded the filter size limit.`);
    chunks.push(chunk);
  }
  const content = Buffer.concat(chunks).toString('utf8');
  if (!content.startsWith('[Adblock Plus ') || !content.includes(`! Title: ${title}\n`) || size < 50_000) {
    throw new Error(`The downloaded ${title} filters could not be verified.`);
  }
  return content;
}

module.exports = { Blocker };
