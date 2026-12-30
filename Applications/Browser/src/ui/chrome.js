'use strict';

const $ = id => document.getElementById(id);
const icons = {
  plus: '<path d="M12 5v14M5 12h14"/>',
  close: '<path d="m6 6 12 12M18 6 6 18"/>',
  left: '<path d="M20 12H4m6-6-6 6 6 6"/>',
  right: '<path d="M4 12h16m-6-6 6 6-6 6"/>',
  up: '<path d="m6 15 6-6 6 6"/>',
  down: '<path d="m6 9 6 6 6-6"/>',
  refresh: '<path d="M20 11a8 8 0 1 0-2 6m2-12v6h-6"/>',
  spinner: '<circle cx="12" cy="12" r="9" opacity=".25"/><path d="M12 3a9 9 0 0 1 9 9"/>',
  search: '<circle cx="10.5" cy="10.5" r="5.5"/><path d="m15 15 4.5 4.5"/>',
  zoom: '<circle cx="10.5" cy="10.5" r="6"/><path d="m15 15 4.5 4.5M8 10.5h5m-2.5-2.5v5"/>',
  shield: '<path d="m12 3 7.5 3v5c0 4.5-3 7.8-7.5 10-4.5-2.2-7.5-5.5-7.5-10V6L12 3Z"/><path d="m8.75 11.75 2.25 2.25 4.25-4.25"/>',
  moon: '<path d="M20.5 15.3A8.6 8.6 0 0 1 8.7 3.5 8.7 8.7 0 1 0 20.5 15.3Z"/>',
  key: '<circle cx="8" cy="16" r="4.25"/><path d="m11 13 9-9m-3 3 2.75 2.75M14 10l2.25 2.25"/>',
  settings: '<path d="M4 8h3.5m5 0H20M4 16h8.5m5 0H20"/><circle cx="10" cy="8" r="2.5"/><circle cx="15" cy="16" r="2.5"/>',
  lock: '<rect x="6" y="10" width="12" height="10" rx="2"/><path d="M9 10V7a3 3 0 0 1 6 0v3"/>',
  star: '<path d="m12 3.5 2.7 5.45 6 .87-4.35 4.25 1.03 6L12 17.25l-5.38 2.82 1.03-6L3.3 9.82l6-.87L12 3.5Z"/>',
  globe: '<circle cx="12" cy="12" r="8"/><path d="M4 12h16m-8-8c-4 4-4 12 0 16m0-16c4 4 4 12 0 16"/>',
  home: '<path d="m3 10 9-7 9 7M5 9v12h14V9m-9 12v-7h4v7"/>',
  folder: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z"/>',
  pencil: '<path d="m13.5 6.5 4 4M5 19l1-4L16 5a2.8 2.8 0 0 1 4 4L10 19l-5 1z"/>',
  cloud: '<path d="M7 18a4 4 0 1 1 .7-8 5 5 0 0 1 9.7 1.5A3.3 3.3 0 1 1 18 18Z"/>',
  spark: '<path d="M12 3c0 5-4 9-9 9 5 0 9 4 9 9 0-5 4-9 9-9-5 0-9-4-9-9Z"/>',
  external: '<path d="M13 5h6v6m0-6-9 9m6 0v5H5V8h5"/>',
  code: '<path d="m8 6-6 6 6 6m8-12 6 6-6 6m-3-14-2 16"/>'
};

function icon(name) {
  return `<svg viewBox="0 0 24 24" aria-hidden="true">${icons[name] || ''}</svg>`;
}
for (const node of document.querySelectorAll('[data-icon]')) node.insertAdjacentHTML('afterbegin', icon(node.dataset.icon));

let state;
let section = 'privacy';
let accountsRequest = 0;
let toastTimer;
let renderedTabs;
let renderedHome;
let renderedBookmarks;
let bookmarkFolder = null;
let bookmarkEdit;
let bookmarkDrag;
let bookmarkDrop;
let siteRuleEdit;
let renderedExceptions;
let renderedPermissionId;
let renderedBlockedPermissions;
let renderedSiteRules;

function notify(message, error = false) {
  const toast = $('toast');
  toast.textContent = message;
  toast.dataset.error = error;
  toast.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { toast.hidden = true; }, error ? 7000 : 4600);
}

async function send(command, value, onError = message => notify(message, true)) {
  try {
    const reply = await window.atomic.command(command, value);
    if (!reply || reply.error) throw new Error(reply?.error || 'ATOMIC could not complete the action.');
    return reply.value;
  } catch (error) {
    onError(error.message);
    return undefined;
  }
}

function button(label, click, css = 'quiet') {
  const node = document.createElement('button');
  node.className = css;
  node.type = 'button';
  node.textContent = label;
  node.addEventListener('click', click);
  return node;
}

function row(title, caption) {
  const item = document.createElement('div');
  item.className = 'row';
  const label = document.createElement('div');
  label.className = 'label';
  const strong = document.createElement('strong');
  strong.textContent = title;
  label.append(strong);
  if (caption) {
    const small = document.createElement('small');
    small.textContent = caption;
    label.append(small);
  }
  item.append(label);
  return item;
}

function drawTabs(current) {
  const snapshot = JSON.stringify([current.active, current.tabs]);
  if (renderedTabs === snapshot) return;
  renderedTabs = snapshot;
  const [home, ...tabs] = current.tabs;
  const drawTab = tab => {
    const tabName = tab.ai ? `AI · ${tab.title}` : tab.title;
    const loading = !tab.home && tab.loading;
    const item = document.createElement('div');
    item.className = `tab${tab.id === current.active ? ' selected' : ''}${loading ? ' tab-loading' : ''}`;
    const select = button('', () => send('tab:select', tab.id), 'tab-main');
    select.setAttribute('aria-pressed', String(tab.id === current.active));
    select.title = loading ? `${tabName} — Loading…` : tabName;
    if (tab.home || loading) select.setAttribute('aria-label', select.title);
    item.append(select);
    const glyph = document.createElement('span');
    glyph.className = tab.ai ? 'tab-icon ai' : 'tab-icon';
    select.append(glyph);
    if (tab.home) {
      const image = document.createElement('img');
      image.src = 'atomic-tab.png';
      image.alt = '';
      glyph.append(image);
    } else {
      const fallback = () => { glyph.innerHTML = icon(tab.ai ? 'spark' : 'globe'); };
      if (loading) {
        glyph.innerHTML = icon('spinner');
      } else if (tab.icon) {
        const image = document.createElement('img');
        image.alt = '';
        image.addEventListener('error', fallback, { once: true });
        image.src = tab.icon;
        glyph.append(image);
      } else fallback();
      const title = document.createElement('span');
      title.className = 'tab-label';
      title.textContent = tabName;
      select.append(title);
      if (loading) {
        const status = document.createElement('span');
        status.className = 'tab-label tab-load-label';
        status.textContent = 'Loading…';
        status.setAttribute('aria-hidden', 'true');
        select.append(status);
      }
      const close = button('', () => send('tab:close', tab.id), 'tab-close');
      close.innerHTML = icon('close');
      close.setAttribute('aria-label', `Close ${tabName}`);
      item.append(close);
    }
    return item;
  };
  if (home) {
    const snapshot = JSON.stringify([home.id, home.id === current.active]);
    if (renderedHome !== snapshot) {
      $('pinned-home').replaceChildren(drawTab(home));
      renderedHome = snapshot;
    }
  }
  $('tabs').replaceChildren(...tabs.map(drawTab));
  if (!document.activeElement?.closest('#tabs')) $('tabs').querySelector('.selected')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}

function showBookmarkFolder(id) {
  return send('bookmarks:show-folder', id);
}

function drawBookmarks(current) {
  const trail = current.bookmarkPath;
  const previousFolder = bookmarkFolder;
  bookmarkFolder = trail.at(-1)?.id ?? null;
  const key = JSON.stringify([current.bookmarkRevision, bookmarkFolder]);
  if (renderedBookmarks === key) return;
  renderedBookmarks = key;
  const path = trail.length ? [{ id: null, title: 'Home' }, ...trail] : [];
  $('bookmark-path').hidden = !path.length;
  $('bookmark-path').replaceChildren(...path.flatMap((part, index) => {
    const last = index === path.length - 1;
    const label = last ? document.createElement('span') : button(part.title, () => showBookmarkFolder(part.id), 'bookmark-action');
    if (last) {
      label.textContent = part.title;
      label.setAttribute('aria-current', 'location');
    } else label.dataset.bookmarkParent = part.id ?? '';
    if (!index) {
      label.innerHTML = icon('home');
      label.title = part.title;
      label.setAttribute('aria-label', part.title);
      return [label];
    }
    const separator = document.createElement('span');
    separator.className = 'bookmark-chevron';
    separator.textContent = '›';
    separator.setAttribute('aria-hidden', 'true');
    return [separator, label];
  }));
  const items = current.bookmarks;
  $('bookmarks-empty').hidden = !bookmarkFolder || Boolean(items.length);
  $('bookmarks').replaceChildren(...items.map(bookmark => {
    const folder = Boolean(bookmark.children);
    const entry = document.createElement('div');
    entry.className = 'bookmark-entry';
    entry.dataset.bookmarkId = bookmark.id;
    if (folder) entry.dataset.folder = '';
    const item = button('', () => folder ? showBookmarkFolder(bookmark.id) : send('bookmarks:open', bookmark.id),
      folder ? 'bookmark-tile folder' : 'bookmark-tile');
    item.draggable = true;
    if (!folder) {
      item.addEventListener('mousedown', event => {
        if (event.button === 1) event.preventDefault();
      });
      item.addEventListener('auxclick', event => {
        if (event.button !== 1) return;
        event.preventDefault();
        void send('bookmarks:open-tab', bookmark.id);
      });
    }
    entry.addEventListener('contextmenu', event => showBookmarkMenu(event, bookmark));
    const glyph = document.createElement('span');
    glyph.className = 'bookmark-glyph';
    if (bookmark.icon) {
      const image = document.createElement('img');
      image.className = 'bookmark-favicon';
      image.alt = '';
      image.draggable = false;
      image.addEventListener('error', () => { glyph.innerHTML = icon('globe'); }, { once: true });
      image.src = bookmark.icon;
      glyph.append(image);
    } else glyph.innerHTML = icon(folder ? 'folder' : 'globe');
    const label = document.createElement('span');
    label.className = 'bookmark-label';
    label.textContent = bookmark.title;
    item.title = folder ? bookmark.title : `${bookmark.title}\n${bookmark.url}`;
    item.append(glyph, label);
    const edit = button('', () => openBookmarkDialog(bookmark), 'icon-button bookmark-edit');
    edit.innerHTML = icon('pencil');
    edit.title = 'Edit ' + bookmark.title;
    edit.setAttribute('aria-label', edit.title);
    entry.append(item, edit);
    return entry;
  }));
  if (bookmarkFolder !== previousFolder) {
    const grid = $('bookmarks');
    grid.scrollTop = 0;
    if (!current.panel && !$('bookmark-dialog').open) {
      const exited = [...grid.children].find(node => node.dataset.bookmarkId === previousFolder);
      (exited?.querySelector('.bookmark-tile') || grid.querySelector('.bookmark-tile') || $('bookmark-folder')).focus();
    }
  }
}

async function showBookmarkMenu(event, bookmark) {
  event.preventDefault();
  const entry = event.currentTarget;
  const action = await send('bookmarks:menu', {
    id: bookmark.id, x: Math.round(event.clientX), y: Math.round(event.clientY)
  });
  if (!entry.isConnected || $('home').hidden) return;
  if (action === 'open') {
    void send('bookmarks:open-tab', bookmark.id);
  } else if (action === 'edit' || action === 'delete') {
    openBookmarkDialog(bookmark);
    if (action === 'delete') confirmBookmarkDelete();
  }
}

function openBookmarkDialog(item = null) {
  const type = item?.children ? 'folder' : 'bookmark';
  bookmarkEdit = { item, folder: bookmarkFolder, type, deleting: false, busy: false };
  $('bookmark-dialog-title').textContent = item ? 'Edit ' + type : 'New folder';
  $('bookmark-save').textContent = item ? 'Save' : 'Create';
  $('bookmark-delete').hidden = !item;
  $('bookmark-delete-message').hidden = true;
  $('bookmark-name-field').hidden = false;
  $('bookmark-name').disabled = false;
  $('bookmark-name').setCustomValidity('');
  $('bookmark-name').value = item?.title || '';
  const address = $('bookmark-address');
  address.value = item?.url || '';
  address.setCustomValidity('');
  address.disabled = !item?.url;
  $('bookmark-address-field').hidden = address.disabled;
  $('bookmark-dialog').showModal();
  $('bookmark-name').focus();
  $('bookmark-name').select();
}

function confirmBookmarkDelete() {
  if (!bookmarkEdit?.item || bookmarkEdit.busy) return;
  const { item, type } = bookmarkEdit;
  bookmarkEdit.deleting = true;
  $('bookmark-dialog-title').textContent = 'Delete ' + type + '?';
  $('bookmark-delete-message').textContent = item.children?.length
    ? `Delete “${item.title}” and everything in it?`
    : `Delete “${item.title}”?`;
  $('bookmark-delete-message').hidden = false;
  $('bookmark-name-field').hidden = true;
  $('bookmark-name').disabled = true;
  $('bookmark-address-field').hidden = true;
  $('bookmark-address').disabled = true;
  $('bookmark-delete').hidden = true;
  $('bookmark-save').textContent = 'Delete ' + type;
  $('bookmark-cancel').focus();
}

function bookmarkDropTarget(event) {
  const parent = event.target.closest('[data-bookmark-parent]');
  if (parent) return { node: parent, side: 'inside', destinationId: parent.dataset.bookmarkParent || null };
  const entry = event.target.closest('.bookmark-entry');
  if (!entry) {
    const grid = event.target.closest('#bookmarks');
    return grid && { node: grid, side: 'end', destinationId: bookmarkFolder };
  }
  if (entry === bookmarkDrag) return null;
  const { left, width } = entry.getBoundingClientRect();
  const fraction = (event.clientX - left) / width;
  if ('folder' in entry.dataset && fraction >= .24 && fraction <= .76) {
    return { node: entry, side: 'inside', destinationId: entry.dataset.bookmarkId };
  }
  const before = fraction < .5;
  return {
    node: entry, side: before ? 'before' : 'after', destinationId: bookmarkFolder,
    beforeId: (before ? entry : entry.nextElementSibling)?.dataset.bookmarkId
  };
}

function showBookmarkDrop(target) {
  if (bookmarkDrop?.node === target?.node && bookmarkDrop?.side === target?.side) return;
  if (bookmarkDrop) delete bookmarkDrop.node.dataset.drop;
  bookmarkDrop = target;
  if (target) target.node.dataset.drop = target.side;
}

function endBookmarkDrag() {
  bookmarkDrag?.classList.remove('dragging');
  bookmarkDrag = null;
  showBookmarkDrop(null);
}

function drawPermissionNotice(notice) {
  $('permission-bar').hidden = !notice;
  if (renderedPermissionId === notice?.id) return;
  renderedPermissionId = notice?.id;
  $('permission-label').textContent = notice ? notice.label + ' blocked' : '';
  $('permission-site').textContent = notice?.origin || '';
  $('permission-site').title = notice?.origin || '';
  const actions = $('permission-actions');
  if (!notice) return actions.replaceChildren();
  const decide = async decision => {
    if (await send('permission:decide', { id: notice.id, decision }) && decision === 'allow') {
      notify('Allowed for this session. Try again on the site or reload the page.');
    }
  };
  actions.replaceChildren(
    button('Not now', () => decide('dismiss')),
    button('Don’t ask again', () => decide('block')),
    button('Allow for this session', () => decide('allow'), 'primary')
  );
}

function drawBlockedPermissions(blocks) {
  const snapshot = JSON.stringify(blocks);
  if (renderedBlockedPermissions === snapshot) return;
  renderedBlockedPermissions = snapshot;
  $('no-blocked-permissions').hidden = Boolean(blocks.length);
  $('blocked-permissions').replaceChildren(...blocks.map(({ origin, permission, label }) => {
    const item = row(origin, label);
    const reset = button('Ask again', () => send('permission:reset', { origin, permission }));
    reset.setAttribute('aria-label', `Ask again for ${label.toLowerCase()} on ${origin}`);
    item.append(reset);
    return item;
  }));
}

function drawSettings(current) {
  if (current.panel === 'settings') drawBlockedPermissions(current.blockedSitePermissions);
  $('filter-mode').value = current.filterMode;
  $('filter-date').textContent = current.filterDate || '';
  const playback = current.protectedPlayback;
  $('playback-unavailable').hidden = Boolean(playback);
  $('playback-experiment').hidden = !playback;
  if (playback) {
    $('playback-enable').checked = playback.enabled;
    const status = playback.restartRequired
      ? `Close and relaunch this test build to ${playback.enabled ? 'enable' : 'disable'} Widevine.`
      : {
          off: 'Widevine is off.',
          ready: `Widevine ${playback.version} is ready. The streaming service still decides whether to allow playback.`,
          failed: 'Widevine could not start. Check your connection and relaunch this test build to retry.'
        }[playback.status];
    if ($('playback-status').textContent !== status) $('playback-status').textContent = status;
  }
  $('playback-open-external').disabled = !current.externalPage;
  $('playback-no-page').hidden = Boolean(current.externalPage);
  $('mcp-state').textContent = current.mcpOrigin ? `Enabled · ${current.mcpOrigin}` : 'Disabled';
  $('mcp-form').hidden = Boolean(current.mcpOrigin);
  $('mcp-disable').hidden = !current.mcpOrigin;
  const integration = current.desktopIntegration;
  $('desktop-integration').checked = integration.requested;
  $('desktop-integration').disabled = !integration.available && !integration.requested;
  const integrationStatus = integration.restart
    ? `Close and reopen Browser to ${integration.requested ? 'enable' : 'disable'} integration.`
    : integration.active ? 'Integration is on. History, cookies and tabs stay on this device.'
    : integration.available ? 'Integration is off. Your Browser data stays on this device.'
    : 'Integration is unavailable outside ATOMIC Desktop. Your Browser data stays on this device.';
  const desktopStatus = $('desktop-integration-status');
  if (desktopStatus.textContent !== integrationStatus) desktopStatus.textContent = integrationStatus;
  $('bookmark-sync-controls').hidden = !integration.active;
  $('bookmark-sync').checked = current.bookmarkSync?.enabled === true;
  $('bookmark-sync-path').textContent = current.bookmarkSync?.path || '';
  if (current.siteRuleRegistry) drawSiteRules(current.siteRuleRegistry);
  const exceptions = JSON.stringify(current.bypassedSites);
  if (exceptions !== renderedExceptions) {
    renderedExceptions = exceptions;
    $('exception-list').hidden = !current.bypassedSites.length;
    $('exceptions').replaceChildren(...current.bypassedSites.map(site => {
      const item = row(site);
      item.append(button('Resume blocking', () => send('shield:restore', site)));
      return item;
    }));
  }
}

function drawSiteRules({ connected, canSync, filename, status, rules }) {
  $('site-rule-path').textContent = filename;
  const statusLine = $('site-rule-status');
  if (statusLine.textContent !== status) statusLine.textContent = status;
  $('site-rule-path').hidden = !filename;
  $('connect-site-rules').hidden = !canSync || connected;
  $('disconnect-site-rules').hidden = !connected;
  $('import-site-rules').hidden = connected;
  $('site-rule-drive-help').textContent = canSync
    ? 'Rules can contain JavaScript. Only sync with a Google Drive account you trust.'
    : 'Rules are stored on this device. Enable ATOMIC Desktop integration in Sync to share them.';
  $('site-rule-empty').hidden = Boolean(rules.length);
  const key = JSON.stringify(rules);
  if (key === renderedSiteRules) return;
  renderedSiteRules = key;
  $('site-rule-list').replaceChildren(...[...rules].sort((a, b) => Number(b.matches) - Number(a.matches)).map(rule => {
    const prefix = rule.pathPrefix || '';
    const scope = rule.hosts[0] === '*' ? ['All websites', prefix].filter(Boolean).join(' · ') :
      rule.hosts.map(host => host + prefix).join(', ');
    const item = row(rule.label, scope);
    item.setAttribute('role', 'listitem');
    const detail = document.createElement('small');
    detail.textContent = [rule.type, rule.source, rule.enabled ? 'Enabled' : 'Disabled',
      rule.matches && 'Matches this page', rule.styleOff && 'Styling off on this device'].filter(Boolean).join(' · ');
    item.querySelector('.label').append(detail);
    const edit = button('Edit', () => openSiteRule(rule.id));
    edit.setAttribute('aria-label', `Edit ${rule.label}`);
    item.append(edit);
    return item;
  }));
}

async function openSiteRule(id) {
  const editor = $('site-rule-editor');
  if (editor.open) return;
  const edit = await send('site-rules:details', id);
  if (!edit || editor.open || state.panel !== 'settings' || section !== 'site-rules') return;
  siteRuleEdit = edit;
  const rule = edit.rule;
  const isGlobal = rule?.hosts[0] === '*';
  $('site-rule-editor-title').textContent = rule ? 'Edit site rule' : 'Add site rule';
  $('site-rule-label').value = rule?.label || '';
  $('site-rule-prefix').value = rule?.pathPrefix || '';
  $('site-rule-hosts').value = rule && !isGlobal ? rule.hosts.join(', ') : state.siteRuleRegistry.currentHost;
  $('site-rule-global').checked = isGlobal;
  $('site-rule-enabled').checked = rule?.enabledByDefault ?? true;
  $('site-rule-blocking').checked = Boolean(rule?.whileBlocking);
  $('site-rule-blocking-field').hidden = !rule?.whileBlocking;
  $('site-rule-css').value = rule?.css || '';
  $('site-rule-js').value = rule?.js || '';
  $('site-rule-error').textContent = '';
  $('site-rule-remove').hidden = !rule || rule.source === 'Bundled';
  $('site-rule-remove').textContent = edit.replacesBundled ? 'Restore bundled rule' : 'Remove rule';
  updateSiteRuleScope();
  editor.showModal();
}

function updateSiteRuleScope() {
  const global = $('site-rule-global').checked;
  $('site-rule-hosts-field').hidden = global;
  $('site-rule-hosts').disabled = global;
  $('site-rule-blocking').disabled = global;
  $('site-rule-prefix').disabled = !global && $('site-rule-blocking').checked;
}

async function saveSiteRule(remove = false) {
  const editor = $('site-rule-editor');
  const form = $('site-rule-form');
  if (form.inert || !siteRuleEdit) return;
  const { source, rule } = siteRuleEdit;
  const global = $('site-rule-global').checked;
  const css = $('site-rule-css').value;
  const js = $('site-rule-js').value;
  const error = $('site-rule-error');
  if (!remove && !css.trim() && !js.trim()) {
    error.textContent = 'Enter CSS, JavaScript, or both.';
    return;
  }
  const values = remove ? null : {
    label: $('site-rule-label').value.trim(),
    hosts: global ? ['*'] : $('site-rule-hosts').value.trim().toLowerCase().split(/[\s,]+/),
    pathPrefix: $('site-rule-prefix').disabled ? undefined : $('site-rule-prefix').value.trim() || undefined,
    enabledByDefault: $('site-rule-enabled').checked,
    whileBlocking: !global && $('site-rule-blocking').checked && Boolean(css.trim()),
    css: css.trim() ? css : undefined,
    js: js.trim() ? js : undefined
  };
  error.textContent = '';
  form.inert = true;
  try {
    if (await send('site-rules:save', { source, original: rule, values }, message => { error.textContent = message; })) {
      editor.close();
      notify(remove ? 'Custom rule removed.' : 'Site rule saved.');
    }
  } finally {
    form.inert = false;
  }
}

async function loadAccounts() {
  const request = ++accountsRequest;
  $('accounts').replaceChildren();
  const details = await send('password:details');
  if (!details || request !== accountsRequest) return;
  $('vault-state').textContent = details.available
    ? 'Your local vault is protected by your system keyring.'
    : 'Unlock your system keyring to use local passwords.';
  $('import-passwords').disabled = !details.available;
  $('password-autofill').checked = details.automatic;
  $('cloud-sync').disabled = !details.available || !details.integration;
  $('import-encrypted').disabled = !details.available;
  $('password-sync-desktop').hidden = !details.integration;
  $('password-sync-local').hidden = details.integration;
  $('password-sync-path').textContent = details.driveSyncPath;
  $('login-description').textContent = details.accounts.length
    ? `Choose a login for ${details.origin}.`
    : 'Open an HTTPS sign-in page with a matching saved login.';
  $('accounts').replaceChildren(...details.accounts.map(username => {
    const item = row(username || 'Password only');
    item.append(button('Fill login', async () => {
      if (await send('password:fill', { username, origin: details.origin })) notify('Login filled.');
    }, 'primary'), button('Remove', async () => {
      if (await send('password:remove', { username, origin: details.origin })) {
        notify('Login removed.');
        await loadAccounts();
      }
    }));
    return item;
  }));
}

function setSection(next) {
  section = next;
  for (const item of document.querySelectorAll('[data-section]')) {
    if (item.dataset.section === section) item.setAttribute('aria-current', 'page');
    else item.removeAttribute('aria-current');
  }
  for (const item of document.querySelectorAll('[data-card]')) item.hidden = item.dataset.card !== section;
  if (section === 'vault') void loadAccounts();
}

function drawFind(find) {
  $('find-bar').hidden = !find;
  const input = $('find-query');
  if (!find) input.value = '';
  const matches = find?.query === input.value ? find.matches : null;
  let label = '';
  if (matches === 0) label = 'No matches';
  if (matches > 0) label = find.ordinal ? `${find.ordinal} of ${matches}` : `${matches} matches`;
  const count = $('find-count');
  if (count.textContent !== label) count.textContent = label;
  $('find-previous').disabled = !matches;
  $('find-next').disabled = !matches;
}

function render(next) {
  if (!next) return;
  $('bookmark-sync-status').textContent = next.bookmarkSyncStatus;
  const previous = state;
  state = next;
  drawFind(next.find);
  drawPermissionNotice(next.permissionNotice);
  document.body.classList.toggle('page-fullscreen', next.pageFullscreen);
  const active = next.tabs.find(tab => tab.id === next.active);
  const address = $('address');
  if (document.activeElement !== address || previous?.active !== next.active) address.value = active?.url || '';
  $('address-icon').innerHTML = icon(active?.url?.startsWith('https:') ? 'lock' : active?.url ? 'globe' : 'search');
  $('back').disabled = !next.back;
  $('forward').disabled = !next.forward;
  const refresh = $('refresh');
  const loading = !next.home && active?.loading;
  refresh.disabled = Boolean(next.home);
  refresh.innerHTML = icon(loading ? 'close' : 'refresh');
  refresh.title = loading ? 'Stop loading' : 'Reload';
  refresh.setAttribute('aria-label', refresh.title);
  $('bookmark').disabled = !next.site || active?.ai;
  $('bookmark').classList.toggle('active', next.bookmarked);
  $('bookmark').setAttribute('aria-pressed', String(next.bookmarked));
  $('bookmark').title = next.bookmarked ? 'Remove bookmark' : 'Save bookmark';
  $('bookmark').setAttribute('aria-label', $('bookmark').title);
  const zoom = $('zoom');
  zoom.hidden = next.zoomPercent == null;
  const changedZoom = next.zoomPercent != null && next.zoomPercent !== 100;
  zoom.classList.toggle('zoom-changed', changedZoom);
  zoom.title = `Page zoom (${next.zoomPercent ?? 100}%)`;
  zoom.setAttribute('aria-label', zoom.title);
  $('zoom-percent').hidden = !changedZoom;
  $('zoom-percent').textContent = changedZoom ? `${next.zoomPercent}%` : '';
  $('shield').classList.toggle('accent', next.blocking || next.home);
  const choices = next.loginChoices || 0;
  const choose = choices > 1 ? 'Choose login' : choices ? 'Fill login' : 'Passwords';
  $('passwords').classList.toggle('has-login-choices', Boolean(choices));
  $('passwords').title = choose;
  $('passwords').setAttribute('aria-label', choose);
  $('login-choices').textContent = choose;
  $('login-choices').hidden = !choices;
  const appearance = $('site-appearance');
  const appearanceEnabled = Boolean(next.siteAppearance?.enabled);
  appearance.hidden = !next.siteAppearance;
  appearance.classList.toggle('active', appearanceEnabled);
  appearance.setAttribute('aria-pressed', String(appearanceEnabled));
  appearance.setAttribute('aria-label', next.siteAppearance?.label || 'Site appearance');
  appearance.title = appearanceEnabled ? 'Use the site appearance' : next.siteAppearance?.label || '';
  $('block-count').textContent = next.blocked ? next.blocked > 99 ? '99+' : String(next.blocked) : '';
  $('home').hidden = !next.home || Boolean(next.panel);
  if ($('home').hidden && $('bookmark-dialog').open) $('bookmark-dialog').close();
  $('error-screen').hidden = !next.error || Boolean(next.panel);
  $('load-error').textContent = next.error || '';
  $('panel').hidden = !next.panel;
  $('shield-panel').hidden = next.panel !== 'shield';
  $('password-panel').hidden = next.panel !== 'passwords';
  $('settings-panel').hidden = next.panel !== 'settings';
  for (const name of ['shield', 'passwords', 'settings']) {
    $(name).setAttribute('aria-pressed', String(next.panel === name));
  }
  $('panel-title').textContent = { shield: 'Ad blocking', passwords: 'Passwords', settings: 'Settings' }[next.panel] || '';
  $('panel-subtitle').textContent = next.panel === 'shield' ? next.site || 'ATOMIC Browser' : 'ATOMIC Browser';
  $('shield-description').textContent = next.site
    ? `Blocking is ${next.blocking ? 'on' : 'paused'} for ${next.site} and its subdomains.`
    : 'Open a webpage to change blocking for that site.';
  $('shield-count').textContent = `${next.blocked} blocked on this page`;
  $('shield-toggle').textContent = next.blocking ? 'Pause for this site' : 'Resume for this site';
  $('shield-toggle').disabled = !next.site || active?.ai;
  if (next.panel === 'passwords' && (previous?.panel !== next.panel || previous?.active !== next.active)) void loadAccounts();
  if (next.panel === 'settings' && previous?.panel !== next.panel) setSection(section);
  drawTabs(next);
  if (next.home) drawBookmarks(next);
  drawSettings(next);
}

for (const [id, action] of Object.entries({
  back: 'back', forward: 'forward',
  refresh: 'refresh', 'try-again': 'refresh', 'shield-toggle': 'shield:toggle',
  'google-passwords': 'password:google', 'site-appearance': 'appearance:toggle', zoom: 'zoom:menu'
})) $(id).addEventListener('click', () => send(action));

$('find-query').addEventListener('input', event => {
  drawFind(state?.find);
  void send('find:query', event.target.value);
});
$('find-query').addEventListener('keydown', event => {
  if (event.key !== 'Enter' || event.isComposing) return;
  event.preventDefault();
  void send('find:step', event.shiftKey ? -1 : 1);
});
$('find-previous').addEventListener('click', () => send('find:step', -1));
$('find-next').addEventListener('click', () => send('find:step', 1));
$('find-close').addEventListener('click', () => send('find:close'));

$('bookmark').addEventListener('click', async () => {
  const saved = await send('bookmark');
  if (saved === true) notify('Bookmark saved on Home.');
  if (saved === false) notify('Bookmark removed.');
});
$('bookmark-folder').addEventListener('click', () => openBookmarkDialog());
$('bookmark-cancel').addEventListener('click', () => $('bookmark-dialog').close());
for (const id of ['bookmark-name', 'bookmark-address']) {
  $(id).addEventListener('input', event => event.target.setCustomValidity(''));
}
$('bookmark-delete').addEventListener('click', confirmBookmarkDelete);
$('bookmark-form').addEventListener('submit', async event => {
  event.preventDefault();
  const edit = bookmarkEdit;
  if (!edit || edit.busy) return;
  const { item, folder, deleting } = edit;
  const field = $('bookmark-name');
  const name = field.value.trim();
  if (!deleting && !name) {
    field.setCustomValidity('Enter a title.');
    field.reportValidity();
    return;
  }
  const address = $('bookmark-address');
  if (!address.disabled) {
    const target = URL.parse(address.value);
    if (!target || !['http:', 'https:'].includes(target.protocol) || target.username || target.password) {
      address.setCustomValidity('Enter an HTTP or HTTPS address without credentials.');
      address.reportValidity();
      return;
    }
  }
  edit.busy = true;
  let result;
  if (deleting) result = await send('bookmarks:remove', { id: item.id });
  else if (item) result = await send('bookmarks:edit', { id: item.id, name, url: address.disabled ? undefined : address.value });
  else result = await send('bookmarks:folder', { parentId: folder, name });
  edit.busy = false;
  if (!result || bookmarkEdit !== edit || !$('bookmark-dialog').open) return;
  $('bookmark-dialog').close();
  const id = item?.id ?? result;
  const entry = [...$('bookmarks').children].find(node => node.dataset.bookmarkId === id);
  (entry?.querySelector(item ? '.bookmark-edit' : '.bookmark-tile') ||
    $('bookmarks').querySelector('.bookmark-tile') || $('bookmark-folder')).focus();
});

$('bookmarks-area').addEventListener('dragstart', event => {
  const item = event.target.closest('.bookmark-tile');
  if (!item) return;
  bookmarkDrag = item.closest('.bookmark-entry');
  bookmarkDrag.classList.add('dragging');
  event.dataTransfer.effectAllowed = 'move';
  event.dataTransfer.setData('application/x-atomic-bookmark', bookmarkDrag.dataset.bookmarkId);
  item.addEventListener('dragend', endBookmarkDrag, { once: true });
});
$('bookmarks-area').addEventListener('dragover', event => {
  if (!bookmarkDrag) return;
  const target = bookmarkDropTarget(event);
  showBookmarkDrop(target);
  if (!target) return;
  event.preventDefault();
  event.dataTransfer.dropEffect = 'move';
});
$('bookmarks-area').addEventListener('dragleave', event => {
  if (!$('bookmarks-area').contains(event.relatedTarget)) showBookmarkDrop(null);
});
$('bookmarks-area').addEventListener('drop', event => {
  if (!bookmarkDrag) return;
  event.preventDefault();
  const target = bookmarkDropTarget(event);
  const id = bookmarkDrag.dataset.bookmarkId;
  endBookmarkDrag();
  if (target) void send('bookmarks:move', { id, destinationId: target.destinationId, beforeId: target.beforeId });
});
$('reload-site-styles').addEventListener('click', async () => {
  if (await send('site-rules:reload')) notify('Site rules reloaded.');
});
$('connect-site-rules').addEventListener('click', async () => {
  if (window.confirm('Sync rules via Desktop Drive? Existing Drive rules take precedence. Rules can run JavaScript on websites, so only connect an account you trust.')) {
    await send('site-rules:connect');
  }
});
$('disconnect-site-rules').addEventListener('click', () => send('site-rules:disconnect'));
$('import-site-rules').addEventListener('click', async () => {
  if (window.confirm('Only import trusted rule files. Imported rules can run JavaScript on websites.')) {
    if (await send('site-rules:import')) notify('Site rules imported into this profile.');
  }
});

for (const name of ['shield', 'settings']) $(name).addEventListener('click', () => send('panel', name));
$('passwords').addEventListener('click', async event => {
  if (!state?.loginChoices) return send('panel', 'passwords');
  const bounds = event.currentTarget.getBoundingClientRect();
  const filled = await send('password:choose', { x: Math.round(bounds.left), y: Math.round(bounds.bottom) });
  if (filled) notify('Login filled.');
});
$('close-panel').addEventListener('click', () => send('panel', ''));
$('password-settings').addEventListener('click', () => {
  section = 'vault';
  void send('panel', 'settings');
});
for (const item of document.querySelectorAll('[data-section]')) item.addEventListener('click', () => setSection(item.dataset.section));

for (const [id, field] of [['address-form', 'address'], ['start-form', 'start-search']]) {
  $(id).addEventListener('submit', event => {
    event.preventDefault();
    const input = $(field);
    const value = input.value;
    input.blur();
    if (field === 'start-search') input.value = '';
    void send('navigate', value);
  });
}
$('filter-mode').addEventListener('change', event => send('shield:mode', event.target.value));
$('playback-enable').addEventListener('change', async event => {
  const control = event.currentTarget;
  control.disabled = true;
  try {
    if (await send('playback:enable', control.checked) === undefined) control.checked = state.protectedPlayback.enabled;
  } finally {
    control.disabled = false;
  }
});
$('playback-open-external').addEventListener('click', () => send('playback:open-external', state?.externalPage));
$('update-filters').addEventListener('click', async () => {
  $('update-filters').disabled = true;
  if (await send('shield:update')) notify('Filters updated.');
  $('update-filters').disabled = false;
});
$('import-passwords').addEventListener('click', async () => {
  const result = await send('password:import');
  if (result) {
    notify(`${result.imported} logins imported${result.skipped ? ` · ${result.skipped} rows skipped` : ''}. Delete the plaintext CSV after checking your import.`);
    await loadAccounts();
  }
});
$('password-autofill').addEventListener('change', async event => {
  const previous = !event.target.checked;
  if (await send('password:auto', event.target.checked) === undefined) event.target.checked = previous;
});
$('desktop-integration').addEventListener('change', async event => {
  const control = event.currentTarget;
  if (await send('integration:set', control.checked) !== true) control.checked = state.desktopIntegration.requested;
});
$('bookmark-sync').addEventListener('change', async event => {
  const control = event.currentTarget;
  control.disabled = true;
  await send('bookmarks:sync', control.checked);
  control.checked = state.bookmarkSync?.enabled === true;
  control.disabled = false;
});
$('encrypted-import-form').addEventListener('submit', async event => {
  event.preventDefault();
  const credential = $('import-credential').value;
  $('import-credential').value = '';
  $('import-encrypted').disabled = true;
  const count = await send('password:import-encrypted', credential);
  if (typeof count === 'number') notify(`The local vault now has ${count} logins.`);
  await loadAccounts();
});
$('cloud-form').addEventListener('submit', async event => {
  event.preventDefault();
  const passphrase = $('cloud-passphrase').value;
  $('cloud-passphrase').value = '';
  $('cloud-sync').disabled = true;
  const count = await send('password:cloud-sync', passphrase);
  if (typeof count === 'number') notify(`Synced ${count} logins.`);
  await loadAccounts();
});
$('add-site-rule').addEventListener('click', () => openSiteRule());
for (const id of ['site-rule-global', 'site-rule-blocking']) $(id).addEventListener('change', updateSiteRuleScope);
$('site-rule-form').addEventListener('submit', event => {
  event.preventDefault();
  void saveSiteRule();
});
$('site-rule-cancel').addEventListener('click', () => $('site-rule-editor').close());
$('site-rule-remove').addEventListener('click', () => {
  if (window.confirm('Remove your saved changes for this rule?')) void saveSiteRule(true);
});
$('site-rule-editor').addEventListener('cancel', event => {
  if ($('site-rule-form').inert) event.preventDefault();
});
$('mcp-form').addEventListener('submit', event => {
  event.preventDefault();
  void send('mcp:enable', $('ai-origin').value);
});
$('mcp-disable').addEventListener('click', () => send('mcp:disable'));
$('mcp-config').addEventListener('click', async () => {
  await send('mcp:config');
  notify('MCP client configuration copied.');
});
window.addEventListener('keydown', event => {
  if (event.key === 'Escape' && state?.panel && !$('site-rule-editor').open) void send('panel', '');
});
window.atomic.onState(render);
window.atomic.onFocusFind(() => requestAnimationFrame(() => {
  const input = $('find-query');
  input.focus();
  input.select();
}));
window.atomic.onFocusAddress(target => {
  requestAnimationFrame(() => {
    const input = target === 'start' && !$('home').hidden ? $('start-search') : $('address');
    input.focus();
    input.select();
  });
});
void send('state').then(render);
