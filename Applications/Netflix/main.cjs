const { app, BrowserWindow, components, dialog, Menu } = require('electron');
const { mkdirSync } = require('node:fs');
const path = require('node:path');
const { home, isNetflixPage } = require('./navigation.cjs');

app.setName('ATOMIC Netflix');
app.setDesktopName('local.atomic.Netflix.desktop');
const profile = path.join(app.getPath('appData'), 'ATOMIC Netflix');
mkdirSync(profile, { recursive: true, mode: 0o700 });
app.setPath('userData', profile);
app.enableSandbox();
app.commandLine.appendSwitch('disable-background-networking');

let viewer;

if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (!viewer || viewer.isDestroyed()) return;
    if (viewer.isMinimized()) viewer.restore();
    viewer.focus();
  });
  app.on('window-all-closed', () => app.quit());
  app.whenReady().then(start).catch(error => {
    dialog.showErrorBox('ATOMIC Netflix could not start', error.message);
    app.quit();
  });
}

async function start() {
  if (!components?.WIDEVINE_CDM_ID) throw new Error('Run the app with its Castlabs runtime.');
  let timer;
  try {
    const [widevine] = await Promise.race([
      components.whenReady([components.WIDEVINE_CDM_ID]),
      new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Widevine setup timed out.')), 20_000); })
    ]);
    if (!widevine?.version) throw new Error('No active Widevine version was reported.');
  } catch (error) {
    throw new Error(`Widevine setup failed. Check your connection and relaunch.\n\n${error.message}`);
  } finally {
    clearTimeout(timer);
  }

  viewer = new BrowserWindow({
    width: 1180, height: 760, minWidth: 640, minHeight: 420,
    title: 'ATOMIC Netflix', backgroundColor: '#141414', autoHideMenuBar: true,
    icon: path.join(__dirname, 'desktop', 'atomic-netflix.png'),
    webPreferences: { sandbox: true, contextIsolation: true, nodeIntegration: false }
  });
  const contents = viewer.webContents;
  const profile = contents.session;
  profile.setPermissionCheckHandler((tab, permission, origin) =>
    tab === contents && permission === 'fullscreen' && isNetflixPage(origin));
  profile.setPermissionRequestHandler((tab, permission, respond, details) =>
    respond(tab === contents && permission === 'fullscreen' && details.isMainFrame && isNetflixPage(details.requestingUrl)));
  profile.on('will-download', event => event.preventDefault());

  const guard = event => {
    if (event.isMainFrame && !isNetflixPage(event.url)) event.preventDefault();
  };
  for (const event of ['will-frame-navigate', 'will-redirect']) contents.on(event, guard);
  contents.setWindowOpenHandler(() => ({ action: 'deny' }));

  const openHome = () => contents.loadURL(home).catch(error => {
    if (error.code !== 'ERR_ABORTED') dialog.showErrorBox('Netflix could not open', error.message);
  });
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    { label: 'Navigate', submenu: [
      { label: 'Netflix home', accelerator: 'Alt+Home', click: openHome },
      { label: 'Back', accelerator: 'Alt+Left', click: () => {
        if (contents.navigationHistory.canGoBack()) contents.navigationHistory.goBack();
      } },
      { role: 'reload' }, { role: 'togglefullscreen' }, { role: 'quit' }
    ] }
  ]));
  await openHome();
}
