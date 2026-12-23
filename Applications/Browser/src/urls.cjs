const { isIP } = require('node:net');
const { getDomain } = require('tldts-experimental');

function webUrl(input) {
  try {
    const url = new URL(input);
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password) return null;
    return url;
  } catch {
    return null;
  }
}

function launchUrls(args) {
  return args.flatMap(argument => {
    const url = webUrl(argument);
    return url ? [url.href] : [];
  });
}

function addressTarget(input) {
  const text = input.trim();
  if (!text) return null;
  const explicit = webUrl(text);
  if (explicit) return explicit.href;
  const host = /^(?:localhost|(?:[\p{L}\p{N}-]+\.)+[\p{L}\p{N}-]+|\[[a-f\d:]+\])(?::\d+)?(?:[/?#].*)?$/iu;
  if (!/\s/u.test(text) && host.test(text)) {
    const scheme = /^(?:localhost|127\.0\.0\.1|\[::1\])(?:[:/?#]|$)/i.test(text) ? 'http' : 'https';
    const direct = webUrl(`${scheme}://${text}`);
    if (direct) return direct.href;
  }
  const search = new URL('https://duckduckgo.com/');
  search.searchParams.set('q', text);
  return search.href;
}

function siteKey(input) {
  const url = webUrl(input);
  return url && (getDomain(url.hostname, { allowPrivateDomains: true }) || url.hostname);
}

function aiOrigin(input) {
  const url = webUrl(input);
  if (!url || url.protocol !== 'https:' || url.port && url.port !== '443') return null;
  const hostname = url.hostname.replace(/^\[|\]$/g, '').replace(/\.$/, '');
  if (isIP(hostname) || !getDomain(hostname, { allowPrivateDomains: true, detectIp: true })) return null;
  if (/\.(localhost|local|internal|test|invalid|example|onion)$/i.test(hostname)) return null;
  return url.origin;
}

module.exports = { webUrl, launchUrls, addressTarget, siteKey, aiOrigin };
