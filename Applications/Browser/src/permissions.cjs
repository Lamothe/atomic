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

const permissionLabels = new Map([
  ['media', 'Camera or microphone'],
  ['geolocation', 'Location'],
  ['notifications', 'Notifications']
]);

function permissionOrigin(address) {
  const url = webUrl(address);
  return url?.protocol === 'https:' ? url.origin : null;
}

function permissionKey(origin, permission) {
  return JSON.stringify([origin, permission]);
}

class SitePermissions {
  #grants = new Set();
  #blocks = new Map();
  #notices = new WeakMap();
  #nextId = 1;

  constructor(preferences) {
    this.preferences = preferences;
    const saved = preferences.data.blockedSitePermissions;
    for (const entry of Array.isArray(saved) ? saved : []) {
      const origin = permissionOrigin(entry?.origin);
      const permission = entry?.permission;
      if (origin && permissionLabels.has(permission)) {
        this.#blocks.set(permissionKey(origin, permission), { origin, permission });
      }
    }
  }

  allowed(origin, permission) {
    const key = permissionKey(origin, permission);
    return this.#grants.has(key) && !this.#blocks.has(key);
  }

  offer(tab, origin, permission) {
    if (!origin || !permissionLabels.has(permission)) return false;
    const key = permissionKey(origin, permission);
    if (this.#grants.has(key) || this.#blocks.has(key)) return false;
    let notices = this.#notices.get(tab);
    if (!notices) this.#notices.set(tab, notices = new Map());
    if (notices.has(permission)) return false;
    notices.set(permission, { id: this.#nextId++, origin, permission, label: permissionLabels.get(permission) });
    return true;
  }

  notice(tab, origin) {
    if (!origin) return null;
    for (const notice of this.#notices.get(tab)?.values() ?? []) {
      if (notice?.origin !== origin) continue;
      const key = permissionKey(origin, notice.permission);
      if (!this.#grants.has(key) && !this.#blocks.has(key)) return notice;
    }
    return null;
  }

  forget(tab) {
    this.#notices.delete(tab);
  }

  decide(tab, origin, id, decision) {
    const notice = this.notice(tab, origin);
    if (!notice || notice.id !== id) return false;
    const { permission } = notice;
    const key = permissionKey(origin, permission);
    const notices = this.#notices.get(tab);
    if (decision === 'allow') {
      this.#grants.add(key);
      notices.delete(permission);
    } else if (decision === 'block') {
      const updated = new Map(this.#blocks).set(key, { origin, permission });
      this.#save(updated);
      notices.delete(permission);
    } else if (decision === 'dismiss') {
      // Don't show another notice for this permission until this document is replaced.
      notices.set(permission, null);
    } else return false;
    return true;
  }

  blocked() {
    return [...this.#blocks.values()].map(entry => ({ ...entry, label: permissionLabels.get(entry.permission) }));
  }

  reset(origin, permission) {
    if (typeof origin !== 'string' || !permissionLabels.has(permission)) return false;
    const key = permissionKey(origin, permission);
    if (!this.#blocks.has(key)) return false;
    const updated = new Map(this.#blocks);
    updated.delete(key);
    this.#save(updated);
    return true;
  }

  #save(blocks) {
    this.preferences.set('blockedSitePermissions', [...blocks.values()]);
    this.#blocks = blocks;
  }
}

module.exports = { clipboardWriteAllowed, permissionOrigin, SitePermissions };
