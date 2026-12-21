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
        !Array.isArray(entry.hosts) || !entry.hosts.length || entry.hosts.length > 32 ||
        !(allSites(entry) || entry.hosts.every(validHost)) ||
        (entry.pathPrefix !== undefined && (typeof entry.pathPrefix !== 'string' ||
          !/^\/[^?#]*$/.test(entry.pathPrefix) || entry.pathPrefix.length > 512)) ||
        (entry.enabledByDefault !== undefined && typeof entry.enabledByDefault !== 'boolean') ||
        (entry.whileBlocking !== undefined && typeof entry.whileBlocking !== 'boolean')) throw invalid();

    let { css, js, cosmeticSelector } = resolveAssets(entry, invalid);
    let whileBlocking = entry.whileBlocking === true;
    if (cosmeticSelector !== undefined) {
      if (css !== undefined || js !== undefined || typeof cosmeticSelector !== 'string' ||
          !cosmeticSelector.trim() || /[{}\r\n]/.test(cosmeticSelector)) throw invalid();
      css = `${cosmeticSelector} { display: none !important; }`;
      whileBlocking = true;
    }
    if (css === undefined && js === undefined ||
        [css, js].some(code => code !== undefined && (typeof code !== 'string' || !code.trim())) ||
        (whileBlocking && (!css || entry.pathPrefix !== undefined || !entry.hosts.every(host => dnsHost.test(host))))) {
      throw invalid();
    }
    if (js !== undefined) {
      try {
        new Script(scriptBody(js));
      } catch {
        throw new Error(`Check the JavaScript syntax in site rule ${index + 1}.`);
      }
    }

    ids.add(entry.id);
    const { id, label, hosts, pathPrefix, enabledByDefault = true } = entry;
    return { id, label, hosts, pathPrefix, enabledByDefault, css, js, whileBlocking, source };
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

function readSharedRules(contents, source = 'Shared') {
  let registry;
  try {
    registry = JSON.parse(contents);
  } catch {
    throw new Error('Site rules must be valid JSON.');
  }
  if (registry?.version !== 1) throw new Error('The shared site rule format must have version 1.');
  return parseRules(registry.rules, source);
}

function matchesPath(pathname, prefix) {
  return !prefix || pathname === prefix || pathname.startsWith(prefix.endsWith('/') ? prefix : prefix + '/');
}

function allSites(rule) {
  return rule.hosts.length === 1 && rule.hosts[0] === '*';
}

function matchesSiteRule(url, rule) {
  if (!url) return false;
  if (rule.whileBlocking && rule.js === undefined) return matchesBlockingHost(url.hostname, rule);
  return (allSites(rule) || rule.hosts.includes(url.hostname)) && matchesPath(url.pathname, rule.pathPrefix);
}

function findSiteStyle(input, rules) {
  const url = webUrl(input);
  return rules.find(rule => rule.css !== undefined && !rule.whileBlocking && !allSites(rule) &&
    matchesSiteRule(url, rule)) || null;
}

function globalSiteStyles(input, rules) {
  const url = webUrl(input);
  return rules.filter(rule => rule.css && rule.enabledByDefault && allSites(rule) && matchesSiteRule(url, rule))
    .map(rule => rule.css);
}

function siteStyleEnabled(rule, overrides) {
  const enabled = overrides?.[rule.id];
  return typeof enabled === 'boolean' ? enabled : rule.enabledByDefault === true;
}

function siteCosmeticStyles(hostname, rules) {
  return rules.filter(rule => rule.whileBlocking && rule.enabledByDefault && matchesBlockingHost(hostname, rule))
    .map(rule => rule.css).join('\n');
}

function matchesBlockingHost(hostname, rule) {
  return rule.hosts.some(host => hostname === host || hostname.endsWith('.' + host));
}

function scriptBody(js) {
  return `(function () {\n${js}\n}).call(window);`;
}

function siteScripts(input, rules) {
  const url = webUrl(input);
  if (url?.protocol !== 'https:') return [];
  return rules.filter(rule => rule.js !== undefined && rule.enabledByDefault &&
    matchesSiteRule(url, rule))
    .map(({ id, js, pathPrefix }) => ({
      id,
      code: `(() => {
        if (location.origin !== ${JSON.stringify(url.origin)}) return;
        if (!(${matchesPath.toString()})(location.pathname, ${JSON.stringify(pathPrefix ?? '')})) return;
        ${scriptBody(js)}
      })();`
    }));
}

module.exports = {
  loadSiteStyles, readSharedRules, findSiteStyle, globalSiteStyles, matchesSiteRule,
  siteStyleEnabled, siteCosmeticStyles, siteScripts
};
