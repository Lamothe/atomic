const { webUrl } = require('./urls.cjs');

const clipboardWritePermissions = new Set(['clipboard-write', 'clipboard-sanitized-write']);

// Clicking a site's copy button (such as Gmail's "Copy code") calls
// navigator.clipboard.writeText(), which Chromium only allows after this
// handler grants clipboard-sanitized-write. Chromium still requires a
// focused document and, without a user gesture, a separate clipboard-read
// permission that stays denied, so allowing sanitised writes here does not
// let pages silently overwrite the clipboard. Subframe requests are allowed
// for the same reason: Chromium enforces focus, activation and permissions
// policy for the frame itself.
function clipboardWriteAllowed(permission, requestingOrigin, { ai, tabIsActive, panelOpen }) {
  if (ai || !tabIsActive || panelOpen || !clipboardWritePermissions.has(permission)) return false;
  const url = webUrl(requestingOrigin);
  if (!url) return false;
  const hostname = url.hostname.replace(/^\[|\]$/g, '');
  return url.protocol === 'https:' || ['localhost', '127.0.0.1', '::1'].includes(hostname);
}

module.exports = { clipboardWriteAllowed };
