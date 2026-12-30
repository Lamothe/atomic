const { app, clipboard, components, dialog, Menu, protocol, safeStorage, session, shell } = require('electron');
const { existsSync, mkdirSync, readFileSync, rmSync } = require('node:fs');
const path = require('node:path');
const { Blocker } = require('./blocker.cjs');
const { Bookmarks, stageChromeBookmarks, applyStagedChromeBookmarks } = require('./bookmarks.cjs');
const { BookmarkSync } = require('./bookmark-sync.cjs');
const { BookmarkDrive } = require('./bookmark-drive.cjs');
const { BrowserDrive, DesktopIntegration, driveSyncPath } = require('./desktop-integration.cjs');
const { SiteRuleSync } = require('./site-rule-sync.cjs');
const { BookmarkIcons } = require('./bookmark-icons.cjs');
const { Browser, chromeUrl } = require('./browser.cjs');
const { Preferences, profileDirectory } = require('./profile.cjs');
const { Vault } = require('./vault.cjs');
const { createKeyring } = require('./keyring.cjs');
const { WidevinePlayback } = require('./widevine.cjs');
const { startBridge, descriptorPath } = require('./mcp-bridge.cjs');
const { aiOrigin, launchUrls, siteKey, webUrl } = require('./urls.cjs');

const profile = profileDirectory();
mkdirSync(profile, { recursive: true, mode: 0o700 });
app.setName('ATOMIC Browser');
if (process.platform === 'linux') {
  app.setDesktopName('atomic-browser.desktop');
  const desktops = (process.env.XDG_CURRENT_DESKTOP || '').toUpperCase().split(':');
  // Chromium does not recognize ATOMIC, even though the session provides Secret Service.
  if (desktops.includes('ATOMIC') && !app.commandLine.hasSwitch('password-store')) {
    app.commandLine.appendSwitch('password-store', 'gnome-libsecret');
  }
}
app.setPath('userData', profile);
app.enableSandbox();
app.commandLine.appendSwitch('disable-background-networking');
app.commandLine.appendSwitch('disable-domain-reliability');
app.commandLine.appendSwitch('no-pings');

protocol.registerSchemesAsPrivileged([
  { scheme: 'atomic', privileges: { standard: true, secure: true } }
]);

const ui = new Map([
  ['/index.html', 'text/html; charset=utf-8'],
  ['/chrome.css', 'text/css; charset=utf-8'],
  ['/chrome.js', 'text/javascript; charset=utf-8'],
  ['/atomic-icon.png', 'image/png'],
  ['/atomic-tab.png', 'image/png']
]);

let browser;
let bridge;
let changingAi = false;
const importBookmarks = process.argv.includes('--import-chrome-bookmarks');
const pendingLinks = launchUrls(process.argv);
const widevine = WidevinePlayback.forRuntime(components, app.commandLine.hasSwitch('atomic-experimental-widevine'));

if (!app.requestSingleInstanceLock()) {
  if (importBookmarks) {
    try {
      console.log(JSON.stringify(stageChromeBookmarks(profile)));
      app.exit(0);
    } catch (error) {
      console.error(error.message);
      app.exit(1);
    }
  } else app.quit();
} else if (importBookmarks) {
  app.whenReady().then(() => {
    const bookmarks = new Bookmarks(new Preferences(profile));
    applyStagedChromeBookmarks(profile, bookmarks);
    const result = bookmarks.importChrome();
    console.log(JSON.stringify(result));
    app.quit();
  }).catch(error => {
    console.error(error.message);
    app.exit(1);
  });
} else {
  app.on('second-instance', (_, argv) => {
    pendingLinks.push(...launchUrls(argv));
    if (!browser || browser.closed) return;
    openLaunchLinks();
    if (browser.window.isMinimized()) browser.window.restore();
    browser.window.focus();
  });
  app.on('window-all-closed', () => app.quit());
  app.on('before-quit', () => {
    browser?.bookmarkSync?.stop();
    browser?.siteRuleSync.stop();
    if (bridge) void bridge.close().catch(() => {});
  });
  app.whenReady().then(start).catch(error => {
    dialog.showErrorBox('ATOMIC Browser could not start', error.message);
    app.quit();
  });
}

function openLaunchLinks() {
  for (const url of pendingLinks.splice(0)) {
    if (browser.tabs.size >= 40) break;
    browser.addTab(url);
  }
}

async function start() {
  const { ipcMain } = require('electron');
  const preferences = new Preferences(profile);
  if (widevine) await widevine.start(preferences.data.protectedPlayback);
  const bookmarkIcons = new BookmarkIcons(profile);
  protocol.handle('atomic', request => {
    const url = new URL(request.url);
    if (url.hostname !== 'ui' || url.search) return new Response(null, { status: 404 });
    if (url.pathname.startsWith('/bookmark-icon/')) {
      const bytes = bookmarkIcons.read(url.pathname.slice('/bookmark-icon/'.length));
      return bytes ? new Response(bytes, {
        headers: { 'Content-Type': 'image/png', 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff' }
      }) : new Response(null, { status: 404 });
    }
    const mime = ui.get(url.pathname);
    if (!mime) return new Response(null, { status: 404 });
    const filename = mime === 'image/png'
      ? path.join(__dirname, '..', 'resources', path.basename(url.pathname))
      : path.join(__dirname, 'ui', path.basename(url.pathname));
    const body = readFileSync(filename);
    return new Response(body, {
      headers: {
        'Content-Type': mime,
        'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
        'X-Content-Type-Options': 'nosniff'
      }
    });
  });

  rmSync(descriptorPath(profile), { force: true });
  Menu.setApplicationMenu(null);
  const integration = new DesktopIntegration(preferences);
  const drive = integration.active ? new BrowserDrive() : null;
  const siteRuleSync = new SiteRuleSync(preferences, profile, drive);
  browser = new Browser(preferences, new Blocker(preferences, profile, siteRuleSync.bundled),
    new Vault(profile, createKeyring(app, safeStorage)), bookmarkIcons, siteRuleSync, widevine);
  browser.integration = integration;
  browser.drive = drive;
  if (integration.active) void browser.vault.loadFromBroker();
  applyStagedChromeBookmarks(profile, browser.bookmarks);
  bookmarkIcons.retain(browser.bookmarks.origins());
  browser.profile = session.fromPartition('persist:atomic-web');
  browser.configureSession(browser.profile);
  browser.addTab();
  openLaunchLinks();
  browser.bookmarkSync = new BookmarkSync(browser.bookmarks, () => {
    bookmarkIcons.retain(browser.bookmarks.origins());
    browser.publish();
  }, integration.active ? new BookmarkDrive() : null);
  browser.bookmarkSync.start();
  siteRuleSync.start(changed => browser.siteRulesChanged(changed));

  ipcMain.handle('chrome:command', async (event, action, payload) => {
    if (event.sender !== browser.window.webContents ||
        event.senderFrame !== event.sender.mainFrame || event.senderFrame.url !== chromeUrl) return null;
    try {
      return { value: await command(action, payload) };
    } catch (error) {
      return { error: error instanceof Error ? error.message : 'The operation failed.' };
    }
  });
}

async function command(action, data) {
  const { active, preferences, vault } = browser;
  switch (action) {
    case 'state': return browser.state();
    case 'tab:select': return browser.select(data);
    case 'tab:close': return browser.closeTab(data);
    case 'navigate': return browser.address(data);
    case 'back': return browser.history(-1);
    case 'forward': return browser.history(1);
    case 'refresh': return browser.refresh();
    case 'find:query': return browser.findText(data);
    case 'find:step': return browser.stepFind(data);
    case 'find:close': return browser.closeFind();
    case 'zoom:menu': return browser.zoomMenu();
    case 'permission:decide': return browser.decidePermission(data);
    case 'permission:reset': return browser.resetPermission(data);
    case 'panel':
      if (['', 'shield', 'settings', 'passwords'].includes(data)) browser.setPanel(data);
      return;
    case 'playback:enable':
      if (!widevine || browser.panel !== 'settings' || typeof data !== 'boolean') {
        throw new Error('Protected playback can only be changed in the Widevine test build.');
      }
      preferences.set('protectedPlayback', data);
      browser.publish();
      return data;
    case 'playback:open-external': {
      const page = browser.externalPage();
      if (!page || page.id !== data?.id || page.url !== data?.url) {
        throw new Error('The page is no longer available to open in your default browser.');
      }
      return shell.openExternal(page.url);
    }
    case 'bookmark': return browser.bookmark();
    case 'appearance:toggle': return browser.toggleSiteAppearance();
    case 'site-rules:details': return browser.siteRuleSync.details(data);
    case 'site-rules:save': return browser.siteRuleSync.save(data);
    case 'site-rules:reload': return browser.siteRuleSync.reload();
    case 'integration:set':
      browser.integration.set(data);
      browser.publish();
      return true;
    case 'site-rules:connect':
      return browser.siteRuleSync.connect();
    case 'site-rules:disconnect': return browser.siteRuleSync.disconnect();
    case 'site-rules:import': {
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Import a trusted site rules file', properties: ['openFile'],
        filters: [{ name: 'ATOMIC site rules', extensions: ['json'] }]
      });
      if (choice.canceled) return false;
      await browser.siteRuleSync.importRules(choice.filePaths[0]);
      return true;
    }
    case 'bookmarks:menu': return chooseBookmarkAction(data);
    case 'bookmarks:show-folder': return browser.showBookmarkFolder(data);
    case 'bookmarks:open':
    case 'bookmarks:open-tab': {
      const url = browser.bookmarks.get(data)?.url;
      if (!url) throw new Error('That bookmark could not be found.');
      if (!active.home || browser.panel) return;
      return browser.addTab(url, { activate: action === 'bookmarks:open' }).id;
    }
    case 'bookmarks:folder': {
      const id = browser.bookmarks.createFolder(data?.parentId, data?.name);
      browser.publish();
      return id;
    }
    case 'bookmarks:move':
      browser.bookmarks.move(data?.id, data?.destinationId, data?.beforeId);
      browser.publish();
      return true;
    case 'bookmarks:edit':
      if (browser.bookmarks.edit(data?.id, data?.name, data?.url)) {
        browser.bookmarkIcons.retain(browser.bookmarks.origins());
      }
      browser.publish();
      return true;
    case 'bookmarks:remove':
      browser.bookmarks.remove(data?.id);
      browser.bookmarkIcons.retain(browser.bookmarks.origins());
      browser.publish();
      return true;
    case 'bookmarks:sync':
      await browser.bookmarkSync.configure(data === true);
      return true;
    case 'shield:toggle':
      browser.blocker.toggle(browser.addressOf(active));
      browser.setPanel('');
      return reloadRegularTabs(siteKey(browser.addressOf(active)));
    case 'shield:restore':
      preferences.set('bypassedSites', preferences.data.bypassedSites.filter(site => site !== data));
      return reloadRegularTabs(data);
    case 'shield:update':
      await browser.blocker.update();
      reloadRegularTabs();
      return true;
    case 'shield:mode':
      if (!['ads', 'balanced'].includes(data)) throw new Error('Unknown filtering mode.');
      preferences.set('filterMode', data);
      return reloadRegularTabs();
    case 'password:details': {
      const url = active.aiOrigin ? '' : active.contents.getURL();
      const available = await vault.available();
      return {
        available,
        automatic: preferences.data.passwordAutofill !== false,
        driveSyncPath,
        integration: browser.integration.active,
        accounts: available && !active.error && !active.pending ? await vault.accounts(url) : [],
        origin: webUrl(url)?.origin || ''
      };
    }
    case 'password:google':
      return shell.openExternal('https://passwords.google.com/');
    case 'password:import': {
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Import Google Password Manager export', properties: ['openFile'],
        filters: [{ name: 'Comma-separated values', extensions: ['csv'] }]
      });
      return choice.canceled ? null : vault.import(choice.filePaths[0]);
    }
    case 'password:import-encrypted': {
      if (typeof data !== 'string' || !data || data.length > 256) throw new Error('Enter the original vault credential.');
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Import an existing encrypted ATOMIC vault', properties: ['openFile'],
        filters: [{ name: 'Encrypted ATOMIC vault', extensions: ['encrypted'] }]
      });
      return choice.canceled ? null : vault.importEncrypted(choice.filePaths[0], data);
    }
    case 'password:cloud-sync':
      if (!browser.drive) throw new Error('Enable ATOMIC Desktop integration to sync passwords.');
      if (typeof data !== 'string' || data.length < 12 || data.length > 256) throw new Error('Enter a vault passphrase of 12 to 256 characters.');
      return vault.sync(browser.drive, preferences, data);
    case 'password:fill': {
      const url = browser.passwordPage(active);
      if (!url || url.origin !== data?.origin) throw new Error('Open the matching HTTPS site before filling a login.');
      return browser.fillPassword(active, data.username, url.href);
    }
    case 'password:choose':
      return browser.choosePassword(data);
    case 'password:auto': {
      if (typeof data !== 'boolean') throw new Error('Choose whether to fill saved logins automatically.');
      preferences.set('passwordAutofill', data);
      if (active) active.passwordForm = null;
      return data;
    }
    case 'password:remove': {
      const origin = browser.passwordPage(active)?.origin;
      if (!origin || origin !== data?.origin || typeof data.username !== 'string') {
        throw new Error('Open the matching HTTPS site first.');
      }
      const result = await dialog.showMessageBox(browser.window, {
        type: 'question', message: 'Remove this login from the ATOMIC vault?',
        buttons: ['Keep', 'Remove'], defaultId: 0, cancelId: 0
      });
      if (result.response === 1) await vault.remove(origin, data.username);
      return result.response === 1;
    }
    case 'mcp:enable':
      return setAi(data);
    case 'mcp:disable':
      return setAi('');
    case 'mcp:config': {
      const args = [path.join(__dirname, 'mcp-server.mjs')];
      const config = { command: 'node', args };
      if (process.env.ATOMIC_PROFILE) config.env = { ATOMIC_PROFILE: profile };
      clipboard.writeText(JSON.stringify({ mcpServers: { atomic: config } }, null, 2));
      return;
    }
    default:
      throw new Error('Unknown browser action.');
  }
}

function chooseBookmarkAction(anchor) {
  const item = browser.bookmarks.get(anchor?.id);
  if (!item || !browser.active?.home || browser.panel) return;
  return new Promise(resolve => {
    const actions = [
      { label: 'Edit', click: () => resolve('edit') },
      { label: 'Delete', click: () => resolve('delete') }
    ];
    if (item.url) {
      actions.unshift({ label: 'Open in new tab', click: () => resolve('open') }, { type: 'separator' });
    }
    const [width, height] = browser.window.getContentSize();
    Menu.buildFromTemplate(actions).popup({
      window: browser.window,
      x: Number.isInteger(anchor.x) ? Math.max(0, Math.min(width - 1, anchor.x)) : undefined,
      y: Number.isInteger(anchor.y) ? Math.max(0, Math.min(height - 1, anchor.y)) : undefined,
      callback: () => setImmediate(resolve)
    });
  });
}

function reloadRegularTabs(key) {
  for (const tab of browser.tabs.values()) {
    if (tab.aiOrigin || tab.deferredUrl) continue;
    const address = browser.addressOf(tab);
    if (address && (!key || siteKey(address) === key)) {
      if (tab.error || tab.pending) void browser.navigate(tab, address);
      else tab.contents.reload();
    }
  }
  browser.publish();
}

async function setAi(input) {
  if (changingAi) throw new Error('ATOMIC is changing the AI session.');
  const origin = input === '' ? '' : typeof input === 'string' && aiOrigin(input.trim());
  if (origin === false || origin === null) throw new Error('Enter a public HTTPS origin such as https://example.org.');
  if (bridge && origin) throw new Error('End the current AI session before starting a new one.');
  changingAi = true;
  try {
    if (origin) {
      browser.startAi(origin, session.fromPartition);
      try {
        bridge = await startBridge(profile, (method, args) => browser.aiControl(method, args));
      } catch (error) {
        await browser.stopAi();
        throw error;
      }
    } else {
      if (bridge) await bridge.close();
      bridge = null;
      await browser.stopAi();
    }
    browser.publish();
  } finally {
    changingAi = false;
  }
}
