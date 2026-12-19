const { readFileSync } = require('node:fs');
const path = require('node:path');
const { webUrl } = require('./urls.cjs');

const stylesDirectory = path.join(__dirname, '..', 'resources', 'styles');

function loadSiteStyles(directory = stylesDirectory) {
  const manifest = JSON.parse(readFileSync(path.join(directory, 'site-styles.json'), 'utf8'));
  if (!Array.isArray(manifest)) throw new Error('Site styles must be listed in a JSON array.');
  const ids = new Set();
  return manifest.map((rule, index) => {
    if (!rule || typeof rule.id !== 'string' || !rule.id || ids.has(rule.id) ||
        typeof rule.label !== 'string' || !rule.label ||
        !Array.isArray(rule.hosts) || !rule.hosts.length ||
        !rule.hosts.every(host => typeof host === 'string' && host) ||
        (rule.pathPrefix !== undefined && (typeof rule.pathPrefix !== 'string' || !rule.pathPrefix.startsWith('/'))) ||
        typeof rule.stylesheet !== 'string' || !/^[\w.-]+\.css$/i.test(rule.stylesheet)) {
      throw new Error(`Check site style rule ${index + 1} in site-styles.json.`);
    }
    ids.add(rule.id);
    return { ...rule, css: readFileSync(path.join(directory, rule.stylesheet), 'utf8') };
  });
}

function findSiteStyle(input, rules) {
  const url = webUrl(input);
  if (!url) return null;
  return rules.find(({ hosts, pathPrefix }) => hosts.includes(url.hostname) &&
    (!pathPrefix || pathPrefix === '/' || url.pathname === pathPrefix || url.pathname.startsWith(pathPrefix + '/'))) || null;
}

function siteStyleEnabled(rule, overrides) {
  const enabled = overrides?.[rule.id];
  return typeof enabled === 'boolean' ? enabled : rule.enabledByDefault === true;
}

module.exports = { loadSiteStyles, findSiteStyle, siteStyleEnabled };
