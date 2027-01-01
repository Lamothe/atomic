const { Menu, WebContentsView, app, dialog, shell } = require('electron');
const { spawn } = require('node:child_process');
const { randomUUID } = require('node:crypto');
const { setTimeout: delay } = require('node:timers/promises');
const path = require('node:path');
const { homedir } = require('node:os');
const { accessSync, constants, existsSync } = require('node:fs');
const { addressTarget, siteKey, webUrl } = require('./urls.cjs');
const { clipboardWriteAllowed, permissionOrigin, SitePermissions } = require('./permissions.cjs');
const { Bookmarks } = require('./bookmarks.cjs');
const { loadFavicon } = require('./favicons.cjs');
const { runPasswordFill } = require('./password-fill.cjs');
const { configureSiteUserAgents } = require('./site-user-agents.cjs');
const { findSiteStyle, globalSiteStyles, siteStyleEnabled, siteScripts } = require('./site-styles.cjs');

const chromeOrigin = 'atomic://ui';
const chromeUrl = chromeOrigin + '/index.html';
const loadingBackground = '#151515';
const suiteWindowChrome = path.join(__dirname, '..', '..', 'Shared', 'WindowChrome', 'window.mjs');
const preparedWindowChrome = path.join(__dirname, '..', 'resources', 'WindowChrome', 'window.mjs');
const { createInlineControlsWindow } = require(existsSync(suiteWindowChrome) ? suiteWindowChrome : preparedWindowChrome);
const toolbarHeight = 102;
const findBarHeight = 46;
const permissionBarHeight = 46;
const recentlyClosedLimit = 20;
const downloadGraceMs = 150;
const zoomPercents = [25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400, 500];
const webPreferences = { sandbox: true, contextIsolation: true, nodeIntegration: false, spellcheck: false };

class Browser {
  constructor(preferences, blocker, vault, bookmarkIcons, siteRuleSync, widevine) {
    this.preferences = preferences;
    this.sitePermissions = new SitePermissions(preferences);
    this.bookmarks = new Bookmarks(preferences);
    this.bookmarkFolder = null;
    this.bookmarkIcons = bookmarkIcons;
    this.blocker = blocker;
    this.vault = vault;
    this.siteRuleSync = siteRuleSync;
    this.widevine = widevine;
    this.tabs = new Map();
    this.byContents = new Map();
    this.recentlyClosed = [];
    this.nextId = 1;
    this.active = null;
    this.fullscreenTab = null;
    this.pageFind = null;
    this.panel = '';
    this.closed = false;
    this.window = createInlineControlsWindow({
      title: widevine ? 'ATOMIC Browser — Widevine test' : 'ATOMIC Browser',
      icon: path.join(__dirname, '..', 'resources', 'atomic-launcher.png'),
      width: 1240,
      height: 800,
      minWidth: 660,
      minHeight: 440,
      backgroundColor: loadingBackground,
      autoHideMenuBar: true,
      webPreferences: {
        ...webPreferences,
        preload: path.join(__dirname, 'chrome-preload.cjs')
      }
    }, { origin: chromeOrigin, controlsTarget: '.tabbar' });
    const chrome = this.window.webContents;
    chrome.setWindowOpenHandler(() => ({ action: 'deny' }));
    chrome.on('will-navigate', event => event.preventDefault());
    chrome.on('will-frame-navigate', event => event.preventDefault());
    chrome.on('did-finish-load', () => {
      if (this.active?.home && !this.panel) this.select(this.active.id);
      else this.publish();
    });
    this.attachShortcuts(chrome);
    this.window.on('resize', () => this.layout());
    this.window.on('focus', () => this.watchLogin(this.active));
    this.window.on('enter-full-screen', () => this.layout());
    this.window.on('leave-full-screen', () => this.layout());
    this.window.on('closed', () => {
      this.closed = true;
      for (const tab of this.tabs.values()) {
        this.clearAttempt(tab);
        tab.contents.close();
      }
      this.tabs.clear();
      this.byContents.clear();
    });
    void this.window.loadURL(chromeUrl);
  }

  configureSession(profile, ai = false) {
    if (!ai) {
      // Sites such as WhatsApp Web reject the app product token even with a supported Chromium version.
      const userAgent = profile.getUserAgent();
      const compatibleAgent = userAgent.replace(/ ATOMICBrowser\/[^ ]+(?= |$)/, '');
      if (compatibleAgent !== userAgent) profile.setUserAgent(compatibleAgent);
      configureSiteUserAgents(profile.webRequest);
    }
    if (!ai && process.platform !== 'darwin') {
      const supported = new Set(profile.availableSpellCheckerLanguages);
      const language = app.getPreferredSystemLanguages().find(locale => supported.has(locale));
      if (language) profile.setSpellCheckerLanguages([language]);
    }
    profile.setPermissionCheckHandler((contents, permission, origin, details) => {
      const tab = this.byContents.get(contents?.id);
      if (ai || !tab) return false;
      if (permission === 'fullscreen') return tab === this.active && !this.panel;
      if (clipboardWriteAllowed(permission, origin,
        { ai, tabIsActive: tab === this.active, panelOpen: Boolean(this.panel) })) return true;
      const site = permissionOrigin(details?.securityOrigin || origin);
      return Boolean(details?.isMainFrame && site && this.sitePermissions.allowed(site, permission) &&
        site === this.permissionPage(tab));
    });
    profile.setPermissionRequestHandler((contents, permission, callback, details) => {
      const url = webUrl(details.requestingUrl);
      const tab = this.byContents.get(contents?.id);
      if (ai || !tab || tab !== this.active || !url) return callback(false);
      if (permission === 'fullscreen') return callback(!this.panel);
      if (clipboardWriteAllowed(permission, url,
        { ai, tabIsActive: tab === this.active, panelOpen: Boolean(this.panel) })) return callback(true);
      const origin = details.isMainFrame ? this.permissionPage(tab) : null;
      if (!origin || origin !== url.origin) return callback(false);
      if (this.sitePermissions.allowed(origin, permission)) return callback(true);
      // Never leave a website waiting for a decision. The notice applies to future requests.
      callback(false);
      if (!this.panel && this.sitePermissions.offer(tab, origin, permission)) this.schedulePublish();
    });

    if (ai) profile.on('will-download', event => event.preventDefault());
    else profile.on('will-download', (_, _item, webContents) => this.handleDownload(webContents));
    profile.webRequest.onBeforeRequest({ urls: ['<all_urls>'] }, (details, callback) => {
      const tab = this.byContents.get(details.webContentsId);
      if (ai && !this.permitsAiRequest(details, tab)) return callback({ cancel: true });
      if (!tab) return callback({});
      const topUrl = tab.pending || tab.contents.getURL();
      try {
        if (this.blocker.match(details, topUrl)) {
          tab.blocked++;
          if (tab === this.active) this.schedulePublish();
          return callback({ cancel: true });
        }
      } catch {
        // Ignore frames that disappear while Chromium is handling the request.
      }
      callback({});
    });
  }

  permitsAiRequest(details, tab) {
    const url = webUrl(details.url);
    if (!tab || !url || url.origin !== tab.aiOrigin) return false;
    return ['GET', 'HEAD'].includes(details.method);
  }

  addTab(url, { aiOrigin = '', profile = this.profile, activate = true, reopened } = {}) {
    if (this.tabs.size >= 40) throw new Error('Close a tab before opening another.');
    const home = url === undefined;
    if (home ? this.tabs.size !== 0 : !this.tabs.size || !webUrl(url)) {
      throw new Error('Home must be the first and only tab without a web address.');
    }
    const view = new WebContentsView({
      webPreferences: {
        ...webPreferences, session: profile, spellcheck: !home && !aiOrigin,
        preload: aiOrigin ? undefined : path.join(__dirname, 'page-preload.cjs')
      }
    });
    view.setBackgroundColor(loadingBackground);
    const contents = view.webContents;
    contents.setZoomMode('isolated');
    const foreground = activate || this.active === null;
    // An unseen tab must not start playback before the user selects it.
    const deferredUrl = !foreground && !aiOrigin ? url : undefined;
    const returnToId = !aiOrigin && url && !reopened ? this.active?.id ?? null : null;
    const tab = {
      id: this.nextId++, view, contents, aiOrigin, home,
      closeOnDownload: Boolean(!aiOrigin && url && !reopened), returnToId,
      deferredUrl, pending: reopened?.history ? url || '' : '', blocked: 0, error: '', title: ''
    };
    const before = this.tabs.get(reopened?.beforeId);
    if (before && !before.home) {
      const tabs = [...this.tabs];
      tabs.splice(tabs.findIndex(([id]) => id === reopened.beforeId), 0, [tab.id, tab]);
      this.tabs = new Map(tabs);
    } else {
      this.tabs.set(tab.id, tab);
    }
    this.byContents.set(contents.id, tab);
    view.setVisible(false);
    this.window.contentView.addChildView(view);

    if (!aiOrigin) {
      contents.ipc.on('page:open-magnet', (event, link) => {
        if (tab !== this.active || this.panel || event.senderFrame !== contents.mainFrame ||
            !webUrl(event.senderFrame?.url) || typeof link !== 'string' || !/^magnet:\?/i.test(link)) return;
        this.openMagnet(link);
      });
    }

    const mayNavigate = address => {
      const target = webUrl(address);
      return !tab.home && target && (!aiOrigin || target.origin === aiOrigin);
    };
    for (const name of ['will-navigate', 'will-redirect', 'will-frame-navigate']) {
      contents.on(name, event => {
        if ((name === 'will-navigate' || event.isMainFrame || aiOrigin) && !mayNavigate(event.url)) {
          event.preventDefault();
        }
      });
    }
    contents.setWindowOpenHandler(({ url: target, disposition }) => {
      if (!aiOrigin && mayNavigate(target) && this.tabs.size < 40 &&
          ['foreground-tab', 'background-tab', 'new-window', 'default'].includes(disposition)) {
        this.addTab(target, { activate: disposition !== 'background-tab' });
      }
      return { action: 'deny' };
    });

    contents.on('did-start-navigation', event => {
      if (!event.isMainFrame || event.isSameDocument) return;
      if (tab.attempt?.timer) this.clearAttempt(tab);
      this.clearFind(tab);
      this.sitePermissions.forget(tab);
      tab.pending = event.url;
      tab.passwordForm = null;
      tab.error = '';
      tab.blocked = 0;
      this.publish();
    });
    contents.on('did-redirect-navigation', event => {
      if (event.isMainFrame) tab.pending = event.url;
    });
    contents.on('did-navigate', () => {
      this.clearAttempt(tab);
      tab.closeOnDownload = false;
      tab.pending = '';
      tab.error = '';
      tab.title = '';
      tab.faviconRequest = null;
      tab.favicon = null;
      tab.siteAppearance = undefined;
      tab.blockingStyle = undefined;
      tab.ranSiteScripts = null;
      const rule = this.siteAppearanceFor(tab);
      tab.appearanceLoad = rule && siteStyleEnabled(rule, this.preferences.data.siteStyles) ? {} : null;
      view.setBackgroundColor(loadingBackground);
      this.applyZoom(tab);
      this.publish();
    });
    contents.on('did-navigate-in-page', (_, _url, isMainFrame) => {
      if (!isMainFrame) return;
      this.applySiteAppearance(tab);
      this.applySiteScripts(tab);
      this.publish();
      this.watchLogin(tab);
    });
    contents.on('did-start-loading', () => this.schedulePublish());
    contents.on('found-in-page', (_, result) => {
      const find = this.pageFind;
      if (find?.tab !== tab || find.request !== result.requestId) return;
      if (result.matches >= 0) find.matches = result.matches;
      if (result.activeMatchOrdinal >= 0) find.ordinal = result.activeMatchOrdinal;
      if (result.finalUpdate) this.publish();
    });
    contents.on('did-stop-loading', () => {
      if (!tab.home && !tab.pending && !tab.appearanceLoad) view.setBackgroundColor('#ffffff');
      this.publish();
    });
    contents.on('enter-html-full-screen', () => {
      if (tab !== this.active || this.panel) return this.exitPageFullscreen(tab);
      this.fullscreenTab = tab;
      this.publish();
    });
    contents.on('leave-html-full-screen', () => {
      if (this.fullscreenTab !== tab) return;
      this.fullscreenTab = null;
      this.publish();
    });
    contents.on('zoom-changed', (_, direction) => {
      if (this.active === tab && ['in', 'out'].includes(direction)) this.zoom(direction === 'in' ? 1 : -1);
    });
    contents.on('page-title-updated', (_, title) => {
      tab.title = title;
      this.publish();
    });
    contents.on('page-favicon-updated', () => {
      this.captureFavicon(tab);
    });
    contents.on('did-finish-load', () => {
      if (!tab.faviconRequest) this.captureFavicon(tab);
      this.watchLogin(tab);
    });
    contents.on('did-fail-load', (_, errorCode, description, url, main) => {
      if (main && errorCode !== -3) {
        if (tab.attempt) tab.attempt.failed = true;
        this.fail(tab, url, description);
      }
    });
    contents.on('render-process-gone', () => {
      if (tab.home) return;
      this.clearFind(tab);
      this.sitePermissions.forget(tab);
      if (this.fullscreenTab === tab) {
        this.fullscreenTab = null;
        this.window.setFullScreen(false);
      }
      tab.failedUrl = tab.pending || contents.getURL();
      tab.error = 'The page stopped responding.';
      this.publish();
    });
    contents.on('dom-ready', () => {
      if (tab.home) return;
      tab.ranSiteScripts = new Set();
      this.applyBlockingStyles(tab);
      this.applySiteScripts(tab);
      const loading = tab.appearanceLoad;
      const appearance = this.applySiteAppearance(tab);
      if (loading) {
        // Keep the loading surface visible while the first dark stylesheet is applied.
        void Promise.resolve(appearance).then(() => {
          if (contents.isDestroyed() || tab.appearanceLoad !== loading) return;
          view.setBackgroundColor('#ffffff');
          tab.appearanceLoad = null;
          this.layout();
        });
      }
    });

    this.attachShortcuts(contents);
    contents.on('context-menu', (_, details) => {
      const target = webUrl(details.linkURL);
      const items = [];
      if (details.isEditable && details.misspelledWord && !tab.aiOrigin) {
        const suggestions = details.dictionarySuggestions.slice(0, 5);
        for (const suggestion of suggestions) {
          items.push({ label: suggestion.replaceAll('&', '&&'), click: () => {
            if (tab === this.active && !this.panel && !contents.isDestroyed()) {
              contents.replaceMisspelling(suggestion);
            }
          } });
        }
        if (!suggestions.length) items.push({ label: 'No spelling suggestions', enabled: false });
        items.push({ label: 'Add to dictionary', click: () => profile.addWordToSpellCheckerDictionary(details.misspelledWord) });
        items.push({ type: 'separator' });
      }
      if (target && !tab.aiOrigin && this.tabs.size < 40) {
        items.push({ label: 'Open link in new tab', click: () => this.addTab(target.href) });
      }
      if (details.selectionText) items.push({ role: 'copy' });
      if (details.isEditable) items.push({ role: 'paste' });
      if (items.length) Menu.buildFromTemplate(items).popup({ window: this.window });
    });

    if (foreground) this.select(tab.id);
    else this.publish();
    if (reopened?.history) void this.restoreTabHistory(tab, url, reopened.history);
    else if (url && !deferredUrl) void this.navigate(tab, url);
    return tab;
  }

  openMagnet(link) {
    if (process.platform === 'linux') {
      const data = process.env.XDG_DATA_HOME || path.join(homedir(), '.local', 'share');
      const launcher = ['/usr/bin/atomic-downloader', '/usr/lib/atomic-suite/current/bin/atomic-downloader',
        path.join(data, 'atomic/updater/current/downloader/bin/atomic-downloader'),
        '/usr/local/lib/atomic-suite/current/bin/atomic-downloader'].find(file => {
        try { accessSync(file, constants.X_OK); return true; } catch { return false; }
      });
      const failed = () => {
        if (!this.closed) dialog.showErrorBox('Could not open ATOMIC Downloader',
          'Check that ATOMIC Downloader is installed and appears in your application menu.');
      };
      if (!launcher) return failed();
      const downloader = spawn(launcher, [link], { detached: true, stdio: 'ignore' });
      downloader.on('error', failed);
      downloader.unref();
    } else {
      void shell.openExternal(link).catch(() => {
        if (!this.closed) dialog.showErrorBox('Could not open magnet link',
          'Set a default app for magnet links, then try again.');
      });
    }
  }

  clearAttempt(tab) {
    if (tab?.attempt?.timer) clearTimeout(tab.attempt.timer);
    if (tab) tab.attempt = null;
  }

  hasCommittedPage(tab) {
    const url = tab.contents.isDestroyed() ? '' : tab.contents.getURL();
    return Boolean(webUrl(url));
  }

  handleDownload(webContents) {
    const tab = this.byContents.get(webContents?.id);
    if (!tab || tab.home || tab.contents.isDestroyed()) return;
    const recoverError = tab.error === 'failed' && Boolean(tab.failedUrl);
    if (!tab.closeOnDownload && !tab.attempt && !tab.pending && !recoverError) return;
    this.clearAttempt(tab);
    tab.pending = '';
    if (recoverError) {
      tab.error = '';
      tab.failedUrl = '';
    }
    // A download-only tab has nothing to show. Return to the tab that opened it.
    if (!this.hasCommittedPage(tab)) {
      const returnToId = tab === this.active ? tab.returnToId : null;
      setImmediate(() => {
        if (!this.tabs.has(tab.id) || tab.attempt || tab.pending || this.hasCommittedPage(tab)) return;
        this.closeTab(tab.id, { remember: false, selectId: returnToId });
      });
      return;
    }
    if (!tab.appearanceLoad) tab.view.setBackgroundColor('#ffffff');
    this.publish();
    if (tab === this.active && !this.panel && !tab.error) {
      tab.contents.focus();
      this.watchLogin(tab);
    }
  }

  fail(tab, url, description) {
    this.clearAttempt(tab);
    this.clearFind(tab);
    this.sitePermissions.forget(tab);
    tab.pending = '';
    tab.failedUrl = url;
    tab.error = description.startsWith('ERR_') ? description.slice(4).replaceAll('_', ' ').toLowerCase() : description;
    this.publish();
  }

  async navigate(tab, input) {
    const url = webUrl(input);
    if (!url || tab.aiOrigin && url.origin !== tab.aiOrigin) throw new Error('The address is outside the allowed HTTPS origin.');
    if (tab.home) return this.addTab(url.href).id;
    this.clearAttempt(tab);
    const attempt = { url: url.href, failed: false, timer: null };
    tab.attempt = attempt;
    tab.deferredUrl = undefined;
    tab.pending = url.href;
    tab.error = '';
    this.publish();
    try {
      if (tab.contents.isDestroyed() || tab.attempt !== attempt) return;
      await tab.contents.loadURL(url.href);
    } catch (error) {
      if (tab.contents.isDestroyed() || tab.attempt !== attempt || error.code === 'ERR_ABORTED' || tab.error) return;
      const message = typeof error.code === 'string' ? error.code : 'The page could not be loaded.';
      if (error.code === 'ERR_FAILED' && !attempt.failed && !tab.aiOrigin) {
        // Chromium rejects loadURL with ERR_FAILED just before emitting will-download.
        attempt.timer = setTimeout(() => {
          if (tab.attempt !== attempt || tab.contents.isDestroyed() || tab.error) return;
          this.fail(tab, tab.pending || url.href, message);
        }, downloadGraceMs);
        return;
      }
      this.fail(tab, url.href, message);
    }
  }

  select(id) {
    const tab = this.tabs.get(id);
    if (!tab) return;
    const previousId = this.active?.id ?? null;
    if (this.active !== tab) this.clearFind(this.active);
    if (this.fullscreenTab && this.fullscreenTab !== tab) this.exitPageFullscreen();
    this.active = tab;
    this.panel = '';
    if (tab.deferredUrl) {
      if (previousId !== null && previousId !== tab.id) tab.returnToId = previousId;
      void this.navigate(tab, tab.deferredUrl);
    } else this.publish();
    if (tab.home) {
      this.window.webContents.focus();
      this.window.webContents.send('chrome:focus-address', 'start');
    } else if (!tab.error) tab.contents.focus();
    this.watchLogin(tab);
  }

  async closeTab(id, { remember = true, selectId = null } = {}) {
    const tab = this.tabs.get(id);
    if (!tab || tab.home) return;
    if (this.fullscreenTab === tab) {
      // Let Chromium exit fullscreen before destroying the player and its document.
      await Promise.race([this.exitPageFullscreen(tab), delay(1000, undefined, { ref: false })]);
      if (!this.tabs.has(id)) return;
      if (this.fullscreenTab === tab) {
        this.fullscreenTab = null;
        this.window.setFullScreen(false);
      }
    }
    const ids = [...this.tabs.keys()];
    const position = ids.indexOf(id);
    if (remember) this.rememberClosedTab(tab, ids[position + 1]);
    this.clearAttempt(tab);
    this.clearFind(tab);
    this.tabs.delete(id);
    this.byContents.delete(tab.contents.id);
    this.window.contentView.removeChildView(tab.view);
    tab.contents.close();
    if (this.active !== tab) return this.publish();
    const adjacent = selectId !== null && this.tabs.has(selectId) ? selectId : ids[position + 1] ?? ids[position - 1];
    this.active = null;
    this.select(adjacent);
  }

  rememberClosedTab(tab, beforeId) {
    if (tab.aiOrigin) return;
    const navigation = tab.contents.navigationHistory;
    const index = navigation.getActiveIndex();
    const entries = navigation.getAllEntries();
    // Keep only the fields needed to restore navigation in this session.
    const history = entries[index] && entries.every(({ url }) => webUrl(url))
      ? { index, entries: entries.map(({ url, title }) => ({ url, title })) }
      : null;
    const url = webUrl(history ? entries[index].url : this.addressOf(tab))?.href;
    if (!url) return;
    this.recentlyClosed.push({ url, beforeId, history });
    if (this.recentlyClosed.length > recentlyClosedLimit) this.recentlyClosed.shift();
  }

  reopenClosedTab() {
    const reopened = this.recentlyClosed.at(-1);
    if (!reopened) return;
    this.addTab(reopened.url, { reopened });
    this.recentlyClosed.pop();
  }

  async restoreTabHistory(tab, url, history) {
    try {
      await tab.contents.navigationHistory.restore(history);
    } catch (error) {
      if (!url || tab.contents.isDestroyed() || error.code === 'ERR_ABORTED' || tab.error) return;
      if (!tab.contents.navigationHistory.length()) await this.navigate(tab, url);
      else this.fail(tab, url, error.code || 'The page could not be loaded.');
    }
  }

  address(input) {
    if (typeof input !== 'string' || input.length > 8192) return;
    const target = addressTarget(input);
    if (!target) return;
    if (this.active.aiOrigin) return this.addTab(target).id;
    this.active.closeOnDownload = false;
    return this.navigate(this.active, target);
  }

  refresh() {
    const tab = this.active;
    if (tab.error) return this.navigate(tab, tab.failedUrl || tab.contents.getURL());
    if (tab.contents.isLoading()) tab.contents.stop();
    else if (!tab.home) tab.contents.reload();
  }

  history(direction) {
    const tab = this.active;
    if (this.panel) return this.setPanel('');
    if (tab.home) {
      const trail = this.bookmarks.folderTrail(this.bookmarkFolder);
      if (direction < 0 && trail?.length) this.showBookmarkFolder(trail.at(-2)?.id ?? null);
      return;
    }
    const history = tab.contents.navigationHistory;
    if (direction < 0 && history.canGoBack()) history.goBack();
    if (direction > 0 && history.canGoForward()) history.goForward();
  }

  showBookmarkFolder(id) {
    if (!this.active?.home || this.panel || !this.bookmarks.folderTrail(id)) return;
    this.bookmarkFolder = id;
    this.publish();
  }

  openFind() {
    const tab = this.active;
    if (!tab || tab.home || tab.error || tab.pending || this.panel) return;
    if (!this.pageFind) {
      this.pageFind = { tab, query: '', matches: null, ordinal: 0, request: null };
      this.publish();
    }
    const chrome = this.window.webContents;
    chrome.focus();
    chrome.send('chrome:focus-find');
  }

  findText(query) {
    const find = this.pageFind;
    if (!find || typeof query !== 'string' || query.length > 2048 || query === find.query) return;
    find.query = query;
    find.matches = null;
    find.ordinal = 0;
    const { contents } = find.tab;
    if (query) {
      find.request = contents.findInPage(query, { findNext: true });
    } else {
      find.request = null;
      contents.stopFindInPage('clearSelection');
    }
    this.publish();
  }

  stepFind(direction) {
    const find = this.pageFind;
    if (!find?.matches || (direction !== -1 && direction !== 1)) return;
    find.request = find.tab.contents.findInPage(find.query, { findNext: false, forward: direction === 1 });
  }

  clearFind(tab) {
    const find = this.pageFind;
    if (!find || find.tab !== tab) return false;
    this.pageFind = null;
    if (find.request !== null && !tab.contents.isDestroyed() && !tab.contents.isCrashed()) {
      tab.contents.stopFindInPage('clearSelection');
    }
    return true;
  }

  closeFind() {
    const tab = this.active;
    if (!this.clearFind(tab)) return;
    this.publish();
    tab.contents.focus();
  }

  setPanel(panel) {
    this.panel = this.panel === panel ? '' : panel;
    if (this.panel) {
      this.clearFind(this.active);
      if (this.fullscreenTab) this.exitPageFullscreen();
    }
    this.publish();
    if (this.panel) this.window.webContents.focus();
    else if (!this.active.home && !this.active.error) this.active.contents.focus();
    if (!this.panel) this.watchLogin(this.active);
  }

  addressOf(tab) {
    return tab && !tab.home ? tab.deferredUrl || tab.pending || (tab.error ? tab.failedUrl : tab.contents.getURL()) || '' : '';
  }

  externalPage() {
    const tab = this.active;
    if (this.panel !== 'settings' || !tab || tab.home || tab.aiOrigin || tab.pending || tab.error) return null;
    const url = webUrl(tab.contents.getURL());
    return url && { id: tab.id, url: url.href };
  }

  permissionPage(tab) {
    if (this.closed || !tab || tab.home || tab.aiOrigin || tab.pending || tab.error || tab.contents.isDestroyed()) return null;
    return permissionOrigin(tab.contents.getURL());
  }

  permissionNotice() {
    if (this.panel || this.fullscreenTab) return null;
    return this.sitePermissions.notice(this.active, this.permissionPage(this.active));
  }

  decidePermission(data) {
    if (this.panel || this.fullscreenTab ||
        !this.sitePermissions.decide(this.active, this.permissionPage(this.active), data?.id, data?.decision)) return false;
    this.publish();
    return true;
  }

  resetPermission(data) {
    if (this.panel !== 'settings' || !this.sitePermissions.reset(data?.origin, data?.permission)) return false;
    this.publish();
    return true;
  }

  summarize(tab) {
    return {
      id: tab.id, url: this.addressOf(tab), home: tab.home,
      title: tab.home ? 'Home' : tab.title || webUrl(this.addressOf(tab))?.hostname || 'Page',
      loading: tab.contents.isLoading(), error: tab.error || '', ai: Boolean(tab.aiOrigin)
    };
  }

  state() {
    const tab = this.active;
    const find = this.pageFind;
    const url = this.addressOf(tab);
    const history = tab?.contents.navigationHistory;
    const trail = tab?.home ? this.bookmarks.folderTrail(this.bookmarkFolder) || [] : [];
    const folder = trail.at(-1);
    if (tab?.home) this.bookmarkFolder = folder?.id ?? null;
    const zoomSite = this.zoomSite(tab);
    const appearance = tab && !tab.error ? this.siteAppearanceFor(tab) : null;
    return {
      active: tab?.id,
      tabs: [...this.tabs.values()].map(item => ({
        ...this.summarize(item), icon: !item.pending && !item.error ? item.favicon?.dataUrl : undefined
      })),
      home: tab?.home, error: tab?.error, panel: this.panel,
      pageFullscreen: Boolean(tab && tab === this.fullscreenTab && !this.panel),
      find: find && { query: find.query, matches: find.matches, ordinal: find.ordinal },
      permissionNotice: this.permissionNotice(),
      blockedSitePermissions: this.panel === 'settings' ? this.sitePermissions.blocked() : [],
      back: tab?.home ? trail.length > 0 : history?.canGoBack(),
      forward: !tab?.home && history?.canGoForward(),
      site: siteKey(url), blocking: this.blocker.enabled(url), blocked: tab?.blocked || 0,
      bookmarked: this.bookmarks.has(url),
      loginChoices: !this.panel && tab?.passwordForm?.url === url ? tab.passwordForm.choices : 0,
      zoomPercent: zoomSite ? this.zoomPercent(zoomSite) : null,
      bookmarkPath: trail.map(({ id, title }) => ({ id, title })),
      bookmarks: tab?.home ? this.bookmarkIcons.forDisplay(folder?.children ?? this.bookmarks.items) : [],
      bookmarkRevision: this.bookmarks.revision + this.bookmarkIcons.revision,
      desktopIntegration: this.integration?.state(),
      browserVaultConfigured: this.vault.desktopConfigured,
      integrationIssues: this.integration?.active ?
        [this.bookmarkSync?.status, this.siteRuleSync.status, this.vault.desktopStatus].filter(Boolean) : [],
      siteRuleRegistry: this.panel === 'settings' ? this.siteRuleSync.state(tab?.aiOrigin ? null : webUrl(url)) : null,
      externalPage: this.externalPage(),
      protectedPlayback: this.widevine?.state(this.preferences.data.protectedPlayback),
      siteAppearance: appearance && {
        label: appearance.label, enabled: siteStyleEnabled(appearance, this.preferences.data.siteStyles)
      },
      bypassedSites: this.preferences.data.bypassedSites,
      filterMode: this.preferences.data.filterMode,
      filterDate: this.blocker.lastModified,
      mcpOrigin: this.mcpOrigin || ''
    };
  }

  layout(permissionNotice = this.permissionNotice()) {
    if (this.closed) return;
    const [width, height] = this.window.getContentSize();
    for (const tab of this.tabs.values()) {
      const show = tab === this.active && !tab.home && !tab.error && !tab.appearanceLoad && !this.panel;
      if (show) {
        const y = (tab === this.fullscreenTab ? 0 : toolbarHeight) + (permissionNotice ? permissionBarHeight : 0) +
          (this.pageFind?.tab === tab ? findBarHeight : 0);
        tab.view.setBounds({ x: 0, y, width, height: Math.max(0, height - y) });
      }
      tab.view.setVisible(show);
    }
  }

  publish() {
    if (this.closed) return;
    clearTimeout(this.updateTimer);
    this.updateTimer = null;
    const state = this.state();
    this.layout(state.permissionNotice);
    this.window.webContents.send('chrome:state', state);
  }

  schedulePublish() {
    if (!this.updateTimer) this.updateTimer = setTimeout(() => this.publish(), 120);
  }

  exitPageFullscreen(tab = this.fullscreenTab) {
    if (!tab || tab.contents.isDestroyed()) return;
    return tab.contents.executeJavaScriptInIsolatedWorld(1004, [{
      code: 'document.fullscreenElement ? document.exitFullscreen() : undefined'
    }]).catch(() => {});
  }

  attachShortcuts(contents) {
    contents.on('before-input-event', (event, input) => {
      if (input.type !== 'keyDown' || input.isAutoRepeat) return;
      const command = process.platform === 'darwin' ? input.meta : input.control;
      const key = input.key.toLowerCase();
      const shortcuts = {
        l: async () => {
          if (this.fullscreenTab) await this.exitPageFullscreen();
          if (this.closed) return;
          this.window.webContents.focus();
          this.window.webContents.send('chrome:focus-address', 'address');
        },
        f: () => this.openFind(),
        t: () => this.select(this.tabs.keys().next().value),
        w: () => this.closeTab(this.active.id),
        r: () => this.refresh(),
        ',': () => this.setPanel('settings')
      };
      let action = command && !input.alt && !input.shift ? shortcuts[key] : null;
      if (command && input.shift && !input.alt && key === 't') action = () => this.reopenClosedTab();
      if (key === 'escape') {
        if (this.pageFind) action = () => this.closeFind();
        else if (this.fullscreenTab?.contents === contents) action = () => this.exitPageFullscreen();
      }
      if (command && !input.alt) {
        if (['+', '=', 'add'].includes(key) || input.code === 'NumpadAdd') action = () => this.zoom(1);
        if (['-', 'subtract'].includes(key) || input.code === 'NumpadSubtract') action = () => this.zoom(-1);
        if (key === '0' && !input.shift) action = () => this.zoom(0);
      }
      if (key === 'f5') action = () => this.refresh();
      if (input.alt && key === 'arrowleft') action = () => this.history(-1);
      if (input.alt && key === 'arrowright') action = () => this.history(1);
      if (command && key === 'tab') action = () => {
        const ids = [...this.tabs.keys()];
        this.select(ids[(ids.indexOf(this.active.id) + ids.length + (input.shift ? -1 : 1)) % ids.length]);
      };
      if (!action) return;
      event.preventDefault();
      try { action(); } catch { /* Shortcut can hit the tab limit. */ }
    });
  }

  bookmark() {
    const url = this.addressOf(this.active);
    if (!webUrl(url) || this.active.aiOrigin) return;
    const saved = this.bookmarks.toggle(url, this.summarize(this.active).title);
    if (saved) this.cacheBookmarkIcon(this.active);
    else this.bookmarkIcons.retain(this.bookmarks.origins());
    this.publish();
    return saved;
  }

  captureFavicon(tab) {
    if (tab.home || tab.aiOrigin || tab.pending || tab.error || tab.contents.isDestroyed()) return;
    const origin = webUrl(tab.contents.getURL())?.origin;
    if (!origin) return;
    const request = {};
    tab.faviconRequest = request;
    void loadFavicon(tab.contents, origin).then(image => {
      if (tab.faviconRequest !== request || !this.tabs.has(tab.id) ||
          tab.pending || tab.error || tab.contents.isDestroyed() || webUrl(tab.contents.getURL())?.origin !== origin) return;
      const dataUrl = image && `data:image/png;base64,${image.toString('base64')}`;
      if (tab.favicon?.dataUrl === dataUrl || !tab.favicon && !image) return;
      tab.favicon = image ? { origin, image, dataUrl } : null;
      this.cacheBookmarkIcon(tab);
      this.schedulePublish();
    }).catch(() => {});
  }

  cacheBookmarkIcon(tab) {
    const favicon = tab.favicon;
    if (!favicon || tab.pending || tab.error || !this.bookmarks.origins().has(favicon.origin)) return;
    try {
      this.bookmarkIcons.store(favicon.origin, favicon.image);
    } catch {
      // A cache write failure must not hide the tab's favicon or undo a bookmark.
    }
  }

  passwordPage(tab) {
    if (!tab || tab !== this.active || tab.aiOrigin || tab.home || tab.pending || tab.error || tab.contents.isDestroyed()) return null;
    const url = webUrl(tab.contents.getURL());
    return url?.protocol === 'https:' ? url : null;
  }

  async watchLogin(tab) {
    const url = this.passwordPage(tab);
    if (!url || this.panel || !this.window.isFocused()) return;
    if (tab.passwordForm?.url !== url.href) tab.passwordForm = { url: url.href, choices: 0 };
    const form = tab.passwordForm;
    if (form.watching || form.handled || form.choices) return;
    const stillActive = () => tab.passwordForm === form && this.passwordPage(tab)?.href === url.href &&
      !this.panel && this.window.isFocused();

    form.watching = true;
    try {
      if (!(await this.vault.accounts(url.href)).length || !stillActive()) return;
      const found = await runPasswordFill(tab.contents, { origin: url.origin, url: url.href, automatic: true, waitForForm: true });
      if (!found || !stillActive()) return;
      const matches = await this.vault.accounts(url.href);
      if (!stillActive()) return;
      if (matches.length === 1 && this.preferences.data.passwordAutofill !== false) {
        form.handled = await this.fillPassword(tab, matches[0], url.href, 'automatic');
      } else if (matches.length) {
        form.choices = matches.length;
        this.publish();
      }
    } catch {
      // A locked or unavailable vault must not interfere with browsing.
    } finally {
      form.watching = false;
    }
  }

  async fillPassword(tab, username, expectedUrl, mode = 'manual') {
    const url = this.passwordPage(tab);
    if (!url || (expectedUrl && expectedUrl !== url.href) || typeof username !== 'string') {
      throw new Error('Open the matching HTTPS site before filling a login.');
    }
    const credential = await this.vault.credential(url.origin, username);
    if (this.passwordPage(tab)?.href !== url.href ||
        (mode === 'automatic' && (this.panel || !this.window.isFocused()))) return false;
    if (!credential) throw new Error('No matching login was found.');
    if (mode === 'manual' && this.panel) this.setPanel('');
    const filled = await runPasswordFill(tab.contents, {
      origin: url.origin, url: url.href, automatic: mode !== 'manual', chosen: mode === 'picker', credential
    });
    if (!filled && mode !== 'automatic') throw new Error('No compatible sign-in form was found on this page.');
    return filled;
  }

  async choosePassword(anchor) {
    const tab = this.active;
    const url = this.passwordPage(tab);
    if (!url || !tab.passwordForm?.choices) return;
    const accounts = await this.vault.accounts(url.href);
    if (!accounts.length || this.passwordPage(tab)?.href !== url.href || !this.window.isFocused()) return;
    return new Promise((resolve, reject) => {
      let picked = false;
      const items = accounts.map(username => ({
        label: username.replaceAll('&', '&&') || 'Password only',
        click: () => {
          picked = true;
          this.fillPassword(tab, username, url.href, 'picker').then(resolve, reject);
        }
      }));
      items.push({ type: 'separator' }, { label: 'Manage logins', click: () => this.setPanel('passwords') });
      const [width, height] = this.window.getContentSize();
      Menu.buildFromTemplate(items).popup({
        window: this.window,
        x: Number.isInteger(anchor?.x) ? Math.max(0, Math.min(width, anchor.x)) : undefined,
        y: Number.isInteger(anchor?.y) ? Math.max(0, Math.min(height, anchor.y)) : undefined,
        callback: () => setImmediate(() => { if (!picked) resolve(); })
      });
    });
  }

  zoomSite(tab) {
    return tab && !tab.home && !tab.error && !tab.pending ? siteKey(tab.contents.getURL()) : null;
  }

  zoomPercent(site) {
    const saved = this.preferences.data.siteZoom?.[site];
    return zoomPercents.includes(saved) ? saved : 100;
  }

  applyZoom(tab) {
    const site = this.zoomSite(tab);
    if (site) tab.contents.setZoomFactor(this.zoomPercent(site) / 100);
  }

  zoom(direction) {
    const site = this.zoomSite(this.active);
    if (!site) return;
    const current = this.zoomPercent(site);
    const next = zoomPercents[Math.max(0, Math.min(zoomPercents.length - 1, zoomPercents.indexOf(current) + direction))];
    const percent = direction ? next : 100;
    if (percent === current) return;
    const values = { ...this.preferences.data.siteZoom, [site]: percent };
    if (percent === 100) delete values[site];
    this.preferences.set('siteZoom', values);
    for (const tab of this.tabs.values()) if (this.zoomSite(tab) === site) this.applyZoom(tab);
    this.publish();
  }

  zoomMenu() {
    const site = this.zoomSite(this.active);
    if (!site) return;
    const percent = this.zoomPercent(site);
    Menu.buildFromTemplate([
      { label: `Page zoom: ${percent}%`, enabled: false },
      { type: 'separator' },
      { label: 'Zoom in', enabled: percent < zoomPercents.at(-1), click: () => this.zoom(1) },
      { label: 'Zoom out', enabled: percent > zoomPercents[0], click: () => this.zoom(-1) },
      { label: 'Reset to 100%', enabled: percent !== 100, click: () => this.zoom(0) }
    ]).popup({ window: this.window });
  }

  toggleSiteAppearance() {
    const rule = this.active && !this.active.error && this.siteAppearanceFor(this.active);
    if (!rule) return;
    const overrides = this.preferences.data.siteStyles;
    this.preferences.set('siteStyles', { ...overrides, [rule.id]: !siteStyleEnabled(rule, overrides) });
    for (const tab of this.tabs.values()) this.applySiteAppearance(tab);
    this.publish();
  }

  siteRulesFor(tab) {
    return tab.aiOrigin ? this.siteRuleSync.bundled : this.siteRuleSync.rules;
  }

  siteAppearanceFor(tab) {
    return findSiteStyle(tab.contents.getURL(), this.siteRulesFor(tab));
  }

  siteRulesChanged(changed) {
    if (changed) {
      for (const tab of this.tabs.values()) {
        if (!tab.ranSiteScripts || tab.pending || tab.error) continue;
        this.applySiteAppearance(tab);
        this.applyBlockingStyles(tab);
      }
    }
    this.publish();
  }

  applySiteAppearance(tab) {
    const rule = this.siteAppearanceFor(tab);
    const styles = globalSiteStyles(tab.contents.getURL(), this.siteRulesFor(tab));
    if (rule && siteStyleEnabled(rule, this.preferences.data.siteStyles)) styles.push(rule.css);
    return this.applyPageStyle(tab, 'siteAppearance', styles.join('\n'));
  }

  applyBlockingStyles(tab) {
    const css = this.blocker.stylesheet(tab.contents.getURL(), this.siteRulesFor(tab));
    return this.applyPageStyle(tab, 'blockingStyle', css);
  }

  applyPageStyle(tab, slot, css) {
    const contents = tab.contents;
    if (contents.isDestroyed()) return;
    const previous = tab[slot];
    if (!css) {
      tab[slot] = undefined;
      if (previous?.key) void contents.removeInsertedCSS(previous.key).catch(() => {});
      return;
    }
    if (previous?.css === css) return previous.ready;
    const appearance = { css, key: previous?.key };
    tab[slot] = appearance;
    appearance.ready = contents.insertCSS(css, { cssOrigin: 'user' }).then(key => {
      if (contents.isDestroyed()) return;
      if (tab[slot] !== appearance) {
        void contents.removeInsertedCSS(key).catch(() => {});
        return;
      }
      if (appearance.key) void contents.removeInsertedCSS(appearance.key).catch(() => {});
      appearance.key = key;
    }).catch(() => { appearance.css = null; });
    return appearance.ready;
  }

  applySiteScripts(tab) {
    if (tab.aiOrigin || tab.pending || tab.error || !tab.ranSiteScripts) return;
    const contents = tab.contents;
    for (const { id, code } of siteScripts(contents.getURL(), this.siteRuleSync.rules)) {
      if (tab.ranSiteScripts.has(id)) continue;
      tab.ranSiteScripts.add(id);
      void contents.executeJavaScriptInIsolatedWorld(1005, [{ code }]).catch(() => {
        console.warn('Site script failed:', id);
      });
    }
  }

  startAi(origin, createSession) {
    this.mcpOrigin = origin;
    this.aiProfile = createSession(`ai-${randomUUID()}`, { cache: false });
    this.configureSession(this.aiProfile, true);
  }

  async stopAi() {
    this.mcpOrigin = '';
    const profile = this.aiProfile;
    this.aiProfile = null;
    for (const tab of this.tabs.values()) if (tab.aiOrigin) this.closeTab(tab.id);
    this.publish();
    if (profile) await profile.clearStorageData();
  }

  async aiControl(method, args) {
    if (!this.mcpOrigin) throw new Error('AI browsing is disabled.');
    const aiTabs = [...this.tabs.values()].filter(tab => tab.aiOrigin);
    if (method === 'list_tabs') return { origin: this.mcpOrigin, tabs: aiTabs.map(tab => this.summarize(tab)) };
    if (['open_tab', 'navigate_tab'].includes(method)) {
      if (webUrl(args?.url)?.origin !== this.mcpOrigin) throw new Error('The address is outside the user-approved origin.');
    }
    if (method === 'open_tab') {
      if (aiTabs.length >= 8) throw new Error('Close an AI tab before opening another.');
      const tab = this.addTab(args.url, { aiOrigin: this.mcpOrigin, profile: this.aiProfile, activate: false });
      return this.summarize(tab);
    }

    const tab = aiTabs.find(item => item.id === args?.tabId);
    if (!tab) throw new Error('AI tab not found.');
    switch (method) {
      case 'close_tab':
        this.closeTab(tab.id);
        return { closed: tab.id };
      case 'navigate_tab':
        void this.navigate(tab, args.url);
        return this.summarize(tab);
      case 'go_back':
        if (tab.contents.navigationHistory.canGoBack()) tab.contents.navigationHistory.goBack();
        return this.summarize(tab);
      case 'read_page':
        return this.readAiPage(tab);
      default:
        throw new Error('Unknown browser control.');
    }
  }

  async readAiPage(tab) {
    const contents = tab.contents;
    if (tab.error || contents.isLoading() || webUrl(contents.getURL())?.origin !== tab.aiOrigin) {
      throw new Error('The AI page has not finished loading successfully.');
    }
    const payload = await contents.executeJavaScriptInIsolatedWorld(1002, [{
      code: `(() => {
        if (location.origin !== ${JSON.stringify(tab.aiOrigin)}) return null;
        const links = [];
        for (const link of document.querySelectorAll('a[href]')) {
          if (links.length === 30) break;
          const href = new URL(link.href, location.href);
          if (href.origin !== location.origin || !link.getClientRects().length || !link.innerText.trim()) continue;
          links.push({ text: link.innerText.trim().slice(0, 200), url: href.href.slice(0, 2048) });
        }
        return { text: document.body?.innerText.slice(0, 12_000) ?? '', links };
      })()`
    }]);
    if (!payload || !this.aiProfile || !this.tabs.has(tab.id)) throw new Error('The AI tab is no longer available.');
    return { ...this.summarize(tab), ...payload };
  }
}

module.exports = { Browser, chromeUrl };
