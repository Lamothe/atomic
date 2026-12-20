const { readFileSync } = require('node:fs');
const path = require('node:path');
const { Script } = require('node:vm');
const { webUrl } = require('./urls.cjs');

const stylesDirectory = path.join(__dirname, '..', 'resources', 'styles');
const ruleId = /^[a-z0-9][\w.-]{0,79}$/i;
const dnsHost = /^(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)*[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/;

function validHost(host) {
  if (typeof host !== 'string' || !host || host.length > 253) return false;
  const url = webUrl('https://' + host);
  return url?.hostname === host && (dnsHost.test(host) || host.startsWith('['));
}

function parseRules(entries, source, resolveAssets = rule => rule) {
  if (!Array.isArray(entries) || entries.length > 512) {
    throw new Error('List up to 512 site rules in a JSON array.');
  }
  const ids = new Set();
  return entries.map((entry, index) => {
    const invalid = () => new Error(`Check site rule ${index + 1}.`);
    if (!entry || typeof entry.id !== 'string' || !ruleId.test(entry.id) || ids.has(entry.id) ||
        typeof entry.label !== 'string' || !entry.label.trim() || entry.label.length > 160 ||
        !Array.isArray(entry.hosts) || !entry.hosts.length || entry.hosts.length > 32 || !entry.hosts.every(validHost) ||
        (entry.pathPrefix !== undefined && (typeof entry.pathPrefix !== 'string' ||
          !/^\/[^?#]*$/.test(entry.pathPrefix) || entry.pathPrefix.length > 512)) ||
        (entry.enabledByDefault !== undefined && typeof entry.enabledByDefault !== 'boolean')) throw invalid();

    const { css, js, cosmeticSelector } = resolveAssets(entry, invalid);
    const payloads = [css, js, cosmeticSelector].filter(value => value !== undefined);
    if (payloads.length !== 1 || typeof payloads[0] !== 'string' || !payloads[0].trim() ||
        (cosmeticSelector !== undefined && (entry.pathPrefix !== undefined || !entry.hosts.every(host => dnsHost.test(host)) ||
          /[{}\r\n]/.test(cosmeticSelector)))) throw invalid();
    if (js !== undefined) {
      try {
        new Script(scriptBody(js));
      } catch {
        throw new Error(`Check the JavaScript syntax in site rule ${index + 1}.`);
      }
    }

    ids.add(entry.id);
    const { id, label, hosts, pathPrefix, enabledByDefault = true } = entry;
    return { id, label, hosts, pathPrefix, enabledByDefault, css, js, cosmeticSelector, source };
  });
}

function loadSiteStyles(directory = stylesDirectory) {
  const manifest = JSON.parse(readFileSync(path.join(directory, 'site-styles.json'), 'utf8'));
  return parseRules(manifest, 'Bundled', (entry, invalid) => {
    const readAsset = (filename, extension) => {
      if (filename === undefined) return undefined;
      if (typeof filename !== 'string' || !/^[\w.-]+$/.test(filename) || path.extname(filename).toLowerCase() !== extension) {
        throw invalid();
      }
      return readFileSync(path.join(directory, filename), 'utf8');
    };
    return {
      css: readAsset(entry.stylesheet, '.css'),
      js: readAsset(entry.script, '.js'),
      cosmeticSelector: entry.cosmeticSelector
    };
  });
}

function readSharedRules(contents) {
  let registry;
  try {
    registry = JSON.parse(contents);
  } catch {
    throw new Error('Shared rules must be valid JSON.');
  }
  if (registry?.version !== 1) throw new Error('The shared site rule format must have version 1.');
  return parseRules(registry.rules, 'Shared');
}

function matchesPath(pathname, prefix) {
  return !prefix || pathname === prefix || pathname.startsWith(prefix.endsWith('/') ? prefix : prefix + '/');
}

function findSiteStyle(input, rules) {
  const url = webUrl(input);
  if (!url) return null;
  return rules.find(rule => rule.js === undefined && rule.cosmeticSelector === undefined &&
    rule.hosts.includes(url.hostname) && matchesPath(url.pathname, rule.pathPrefix)) || null;
}

function siteStyleEnabled(rule, overrides) {
  const enabled = overrides?.[rule.id];
  return typeof enabled === 'boolean' ? enabled : rule.enabledByDefault === true;
}

function siteCosmeticStyles(hostname, rules) {
  return rules.filter(rule => rule.cosmeticSelector !== undefined && rule.enabledByDefault &&
    rule.hosts.some(host => hostname === host || hostname.endsWith('.' + host)))
    .map(rule => `${rule.cosmeticSelector} { display: none !important; }`).join('\n');
}

function scriptBody(js) {
  return `(function () {\n${js}\n}).call(window);`;
}

function siteScripts(input, rules) {
  const url = webUrl(input);
  if (url?.protocol !== 'https:') return [];
  return rules.filter(rule => rule.js !== undefined && rule.enabledByDefault &&
    rule.hosts.includes(url.hostname) && matchesPath(url.pathname, rule.pathPrefix))
    .map(({ id, js, pathPrefix }) => ({
      id,
      code: `(() => {
        if (location.origin !== ${JSON.stringify(url.origin)}) return;
        if (!(${matchesPath.toString()})(location.pathname, ${JSON.stringify(pathPrefix ?? '')})) return;
        ${scriptBody(js)}
      })();`
    }));
}

module.exports = { loadSiteStyles, readSharedRules, findSiteStyle, siteStyleEnabled, siteCosmeticStyles, siteScripts };
