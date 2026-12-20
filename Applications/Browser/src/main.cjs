const { app, clipboard, dialog, Menu, protocol, safeStorage, session, shell } = require('electron');
const { existsSync, mkdirSync, readFileSync, rmSync } = require('node:fs');
const path = require('node:path');
const { Blocker } = require('./blocker.cjs');
const { Bookmarks, stageChromeBookmarks, applyStagedChromeBookmarks } = require('./bookmarks.cjs');
const { BookmarkSync } = require('./bookmark-sync.cjs');
const { SiteRuleSync } = require('./site-rule-sync.cjs');
const { BookmarkIcons } = require('./bookmark-icons.cjs');
const { Browser, chromeUrl } = require('./browser.cjs');
const { Preferences, profileDirectory } = require('./profile.cjs');
const { Vault } = require('./vault.cjs');
const { invokePlugin, pluginHost, sample, jsSample } = require('./plugins.cjs');
const { startBridge, descriptorPath } = require('./mcp-bridge.cjs');
const { aiOrigin, siteKey, webUrl } = require('./urls.cjs');

const profile = profileDirectory();
mkdirSync(profile, { recursive: true, mode: 0o700 });
app.setName('ATOMIC Browser');
if (process.platform === 'linux') {
  app.setDesktopName('local.atomic.Browser.desktop');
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
  ['/atomic-icon.png', 'image/png']
]);

let browser;
let bridge;
let changingAi = false;
const importBookmarks = process.argv.includes('--import-chrome-bookmarks');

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
  app.on('second-instance', () => {
    if (!browser || browser.closed) return;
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

function start() {
  const { ipcMain } = require('electron');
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
    const filename = url.pathname === '/atomic-icon.png'
      ? path.join(__dirname, '..', 'resources', 'atomic-icon.png')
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
  const preferences = new Preferences(profile);
  const siteRuleSync = new SiteRuleSync(preferences, profile);
  browser = new Browser(preferences, new Blocker(preferences, profile, siteRuleSync.bundled),
    new Vault(profile, safeStorage), bookmarkIcons, siteRuleSync);
  applyStagedChromeBookmarks(profile, browser.bookmarks);
  bookmarkIcons.retain(browser.bookmarks.origins());
  browser.profile = session.fromPartition('persist:atomic-web');
  browser.configureSession(browser.profile);
  browser.addTab();
  browser.bookmarkSync = new BookmarkSync(browser.bookmarks, () => {
    bookmarkIcons.retain(browser.bookmarks.origins());
    browser.publish();
  });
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
    case 'tab:new': return browser.addTab().id;
    case 'tab:select': return browser.select(data);
    case 'tab:close': return browser.closeTab(data);
    case 'navigate': return browser.address(data);
    case 'back': return browser.history(-1);
    case 'forward': return browser.history(1);
    case 'refresh': return browser.refresh();
    case 'zoom:menu': return browser.zoomMenu();
    case 'panel':
      if (['', 'shield', 'settings', 'passwords'].includes(data)) browser.setPanel(data);
      return;
    case 'bookmark': return browser.bookmark();
    case 'appearance:toggle': return browser.toggleSiteAppearance();
    case 'appearance:reload': return browser.siteRuleSync.reload();
    case 'appearance:folder': {
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Choose a trusted folder for shared site rules',
        defaultPath: preferences.data.siteRulesFile ? path.dirname(preferences.data.siteRulesFile) : preferences.data.cloudFolder,
        properties: ['openDirectory']
      });
      if (!choice.canceled) await browser.siteRuleSync.connect(choice.filePaths[0]);
      return;
    }
    case 'appearance:disconnect': return browser.siteRuleSync.disconnect();
    case 'appearance:show-file': {
      const filename = browser.siteRuleSync.source.filename;
      if (filename && existsSync(filename)) shell.showItemInFolder(filename);
      else throw new Error('The shared rule file is unavailable.');
      return;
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
      await browser.bookmarkSync.configure(preferences.data.cloudFolder, data === true);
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
    case 'password:details':
      return {
        available: vault.available(),
        automatic: preferences.data.passwordAutofill !== false,
        cloudFolder: preferences.data.cloudFolder || '',
        bookmarkSync: preferences.data.bookmarkSync?.enabled === true,
        bookmarkSyncPath: preferences.data.bookmarkSync?.directory || '',
        accounts: active.aiOrigin || active.error || active.pending ? [] : vault.accounts(active.contents.getURL()),
        origin: active.aiOrigin ? '' : webUrl(active.contents.getURL())?.origin
      };
    case 'password:google':
      return shell.openExternal('https://passwords.google.com/');
    case 'password:import': {
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Import Google Password Manager export', properties: ['openFile'],
        filters: [{ name: 'Comma-separated values', extensions: ['csv'] }]
      });
      return choice.canceled ? null : vault.import(choice.filePaths[0]);
    }
    case 'password:cloud-folder': {
      const choice = await dialog.showOpenDialog(browser.window, {
        title: 'Choose a cloud-synced folder', properties: ['openDirectory']
      });
      if (!choice.canceled) preferences.set('cloudFolder', choice.filePaths[0]);
      return preferences.data.cloudFolder || '';
    }
    case 'password:cloud-sync':
      if (!preferences.data.cloudFolder || typeof data !== 'string') throw new Error('Choose a cloud folder and enter its vault passphrase.');
      return vault.sync(preferences.data.cloudFolder, data);
    case 'password:fill':
      return browser.fillPassword(active, data);
    case 'password:choose':
      return browser.choosePassword(data);
    case 'password:auto': {
      if (typeof data !== 'boolean') throw new Error('Choose whether to fill saved logins automatically.');
      preferences.set('passwordAutofill', data);
      if (active) active.passwordForm = null;
      return data;
    }
    case 'password:remove': {
      const origin = !active.aiOrigin && webUrl(active.contents.getURL())?.origin;
      if (!origin?.startsWith('https:') || typeof data !== 'string') throw new Error('Open the matching HTTPS site first.');
      const result = await dialog.showMessageBox(browser.window, {
        type: 'question', message: 'Remove this login from the ATOMIC vault?',
        buttons: ['Keep', 'Remove'], defaultId: 0, cancelId: 0
      });
      if (result.response === 1) vault.remove(origin, data);
      return result.response === 1;
    }
    case 'plugin:status':
      return { ready: existsSync(pluginHost), sample: existsSync(sample), jsSample: existsSync(jsSample) };
    case 'plugin:add':
      return addPlugin(data);
    case 'plugin:toggle':
      preferences.set('plugins', preferences.data.plugins.map(plugin => plugin.id === data ? { ...plugin, enabled: !plugin.enabled } : plugin));
      return browser.publish();
    case 'plugin:remove':
      preferences.set('plugins', preferences.data.plugins.filter(plugin => plugin.id !== data));
      return browser.publish();
    case 'plugin:run': {
      const plugin = preferences.data.plugins.find(item => item.id === data && item.enabled);
      const url = webUrl(active.contents.getURL());
      if (!plugin || !url || active.aiOrigin || active.error || active.pending) throw new Error('Open a regular webpage and enable the plugin first.');
      return (await invokePlugin({ operation: 'run', path: plugin.path, id: plugin.id, page: {
        title: active.contents.getTitle().slice(0, 500), origin: url.origin
      } })).text;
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
    case 'copy':
      if (typeof data === 'string' && data.length <= 8000) clipboard.writeText(data);
      return;
    default:
      throw new Error('Unknown browser action.');
  }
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

async function addPlugin(source) {
  let pluginPath = source === 'js-sample' ? jsSample : source === 'sample' ? sample : '';
  if (!pluginPath) {
    const choice = await dialog.showOpenDialog(browser.window, {
      title: 'Select a trusted plugin', properties: ['openFile'],
      filters: [{ name: 'Plugin modules', extensions: ['js', 'mjs', 'ts', 'mts', 'dll'] }]
    });
    if (choice.canceled) return;
    [pluginPath] = choice.filePaths;
    const choiceToRun = await dialog.showMessageBox(browser.window, {
      type: 'warning', message: 'Load this plugin?',
      detail: `${pluginPath}\nPlugins run with your operating system permissions. Load modules you trust.`,
      buttons: ['Cancel', 'Load plugin'], defaultId: 0, cancelId: 0
    });
    if (choiceToRun.response !== 1) return;
  }
  const { info } = await invokePlugin({ operation: 'inspect', path: pluginPath });
  const { preferences } = browser;
  if (preferences.data.plugins.some(plugin => plugin.id === info.id)) throw new Error('A plugin with this ID is already installed.');
  preferences.set('plugins', [...preferences.data.plugins, { ...info, path: pluginPath, enabled: true }]);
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
