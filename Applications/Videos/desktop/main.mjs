import { BrowserWindow, WebContentsView, app, components, dialog, ipcMain, protocol, session } from "electron";
import { SERVICES, isServicePage, migrateLegacyProfile, parseStreamingArg } from "./streaming.mjs";
import { parseOpenFileArg } from "./open-file.mjs";
import { keepAppProfile } from '../../Shared/profile.mjs';
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { stat } from "node:fs/promises";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { basename, join } from "node:path";

const scheme = "atomic-videos";
const origin = `${scheme}://app`;
const root = fileURLToPath(new URL("../", import.meta.url));
const chromeBackground = "#101620";
let backend;
let window;
let quitting = false;
let openFileId = null;
let launchVersion = 0;
let handleLaunch;
let playbackFullscreenRequested = false;

// --- Streaming (Netflix / Crunchyroll / Jellyfin) ------------------------
// Widevine is best-effort: the stock Electron runtime has no Widevine CDM
// component registered, and that must never stop local playback. The suite
// build and ./launch-atomic run Videos under the Castlabs runtime instead,
// where registration succeeds and the streaming tabs can play protected
// video. Status is reported to the source bar rather than blocking startup.
let widevineStatus = { state: "starting" };
let widevinePromise = Promise.resolve();
const streamGuests = new Map(); // serviceId -> { view, loaded }
let activeService = null;
let streamingTop = 52; // matches the source bar; renderer reports the real value
let guestFullscreen = false;
let streamError = null;
let serviceVersion = 0;

function startWidevine() {
  if (!components?.WIDEVINE_CDM_ID) {
    widevineStatus = { state: "unavailable", reason: "This Electron runtime has no Widevine component." };
    widevinePromise = Promise.resolve(widevineStatus);
    return;
  }
  let timer;
  widevinePromise = Promise.race([
    components.whenReady([components.WIDEVINE_CDM_ID]),
    new Promise((_, reject) => { timer = setTimeout(() => reject(new Error("Widevine setup timed out.")), 20_000); }),
  ]).then(([widevine]) => {
    clearTimeout(timer);
    if (!widevine?.version) throw new Error("No active Widevine version was reported.");
    widevineStatus = { state: "ready", version: widevine.version };
    return widevineStatus;
  }).catch(error => {
    clearTimeout(timer);
    widevineStatus = { state: "failed", message: error.message };
    return widevineStatus;
  }).finally(sendStreamingState);
}

function activeGuest() {
  return activeService ? streamGuests.get(activeService) : undefined;
}

function sendStreamingState() {
  if (!window || window.isDestroyed()) return;
  const guest = activeGuest();
  const contents = guest?.view.webContents;
  window.webContents.send("streaming:state", {
    activeService,
    requiresWidevine: SERVICES[activeService]?.requiresWidevine ?? false,
    widevine: widevineStatus,
    canGoBack: contents?.navigationHistory.canGoBack() ?? false,
    canGoForward: contents?.navigationHistory.canGoForward() ?? false,
    loading: contents?.isLoading() ?? false,
    title: contents?.getTitle() ?? "",
    url: contents?.getURL() ?? "",
    error: streamError,
  });
}

function applyStreamingBounds() {
  const guest = activeGuest();
  if (!guest || !window || window.isDestroyed()) return;
  const { width, height } = window.getContentBounds();
  const top = guestFullscreen ? 0 : Math.min(Math.max(streamingTop, 0), height);
  guest.view.setBounds({ x: 0, y: top, width, height: height - top });
}

function createGuest(serviceId) {
  const service = SERVICES[serviceId];
  const ses = session.fromPartition(`persist:atomic-${serviceId}`);
  if (service.legacyProfileName && typeof ses.getStoragePath === "function") {
    // First use only: carry the retired ATOMIC Netflix sign-in across.
    migrateLegacyProfile(serviceId, join(app.getPath("appData"), service.legacyProfileName), ses.getStoragePath());
  }
  ses.setPermissionCheckHandler((_contents, permission, _origin, details) =>
    permission === "fullscreen" && details.isMainFrame && isServicePage(serviceId, details.requestingUrl));
  ses.setPermissionRequestHandler((_contents, permission, respond, details) =>
    respond(permission === "fullscreen" && details.isMainFrame && isServicePage(serviceId, details.requestingUrl)));
  ses.on("will-download", event => event.preventDefault());

  const view = new WebContentsView({
    webPreferences: {
      session: ses,
      sandbox: true,
      contextIsolation: true,
      nodeIntegration: false,
      backgroundColor: service.backgroundColor,
    },
  });
  const contents = view.webContents;
  const guard = event => {
    if (event.isMainFrame && !isServicePage(serviceId, event.url)) event.preventDefault();
  };
  for (const event of ["will-frame-navigate", "will-redirect"]) contents.on(event, guard);
  contents.setWindowOpenHandler(() => ({ action: "deny" }));
  for (const event of ["did-start-loading", "did-stop-loading", "did-navigate", "did-navigate-in-page", "page-title-updated"]) {
    contents.on(event, () => { if (activeService === serviceId) sendStreamingState(); });
  }
  contents.on("enter-html-full-screen", () => { guestFullscreen = true; applyStreamingBounds(); });
  contents.on("leave-html-full-screen", () => { guestFullscreen = false; applyStreamingBounds(); });
  contents.on("before-input-event", (event, input) => {
    if (input.type !== "keyDown" || !input.alt) return;
    if (input.key === "Home") { event.preventDefault(); void contents.loadURL(service.home).catch(() => {}); }
    else if (input.key === "ArrowLeft") { event.preventDefault(); if (contents.navigationHistory.canGoBack()) contents.navigationHistory.goBack(); }
    else if (input.key === "ArrowRight") { event.preventDefault(); if (contents.navigationHistory.canGoForward()) contents.navigationHistory.goForward(); }
  });
  return { view, loaded: false };
}

async function openService(serviceId) {
  if (!SERVICES[serviceId] || !window || window.isDestroyed()) return;
  const version = ++serviceVersion;
  // Settle Widevine first so a licence request is not raced. Services that
  // serve no DRM (Jellyfin) skip the wait entirely.
  if (SERVICES[serviceId].requiresWidevine) await widevinePromise;
  if (version !== serviceVersion || !window || window.isDestroyed()) return;
  setPlaybackFullscreen(false);
  let guest = streamGuests.get(serviceId);
  if (!guest) {
    guest = createGuest(serviceId);
    streamGuests.set(serviceId, guest);
  }
  if (activeService && activeService !== serviceId) {
    const previous = activeGuest();
    if (previous) window.contentView.removeChildView(previous.view);
  }
  const alreadyActive = activeService === serviceId;
  activeService = serviceId;
  guestFullscreen = false;
  streamError = null;
  if (!alreadyActive) window.contentView.addChildView(guest.view);
  applyStreamingBounds();
  sendStreamingState();
  if (!guest.loaded) {
    guest.loaded = true;
    try {
      await guest.view.webContents.loadURL(SERVICES[serviceId].home);
    } catch (error) {
      if (version === serviceVersion && error.code !== "ERR_ABORTED") {
        streamError = `${SERVICES[serviceId].label} could not open: ${error.message}`;
      }
    }
    sendStreamingState();
  }
  if (version === serviceVersion && !guest.view.webContents.isDestroyed()) guest.view.webContents.focus();
}

function hideService() {
  serviceVersion += 1;
  const guest = activeGuest();
  if (guest && window && !window.isDestroyed()) window.contentView.removeChildView(guest.view);
  activeService = null;
  guestFullscreen = false;
  sendStreamingState();
}

function isPlayerFrame(event) {
  return window && event.sender === window.webContents && event.senderFrame === window.webContents.mainFrame;
}

function setPlaybackFullscreen(fullscreen) {
  if (!window || window.isDestroyed()) return;
  if (fullscreen ? activeService : !playbackFullscreenRequested) return;
  playbackFullscreenRequested = fullscreen;
  window.setFullScreen(fullscreen);
  window.webContents.send("playback:fullscreen-changed", fullscreen && window.isFullScreen());
}

function launchRequest(argv) {
  const file = parseOpenFileArg(argv, process.cwd());
  if (file) return { file };
  const service = parseStreamingArg(argv);
  return service ? { service } : null;
}

async function openRequestedSource({ file, service }, address, token) {
  const version = ++launchVersion;
  if (service) return openService(service);
  if (!file) return;

  try {
    if (file.error) throw new Error(file.error);
    if (!(await stat(file.path)).isFile()) throw new Error("Choose a regular video file.");
    // Only the main process can register a path. The protocol bridge never
    // forwards the open token, even when a renderer requests this endpoint.
    const response = await fetch(`${address}/internal/open-file`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-Atomic-Videos-Token": token,
        "X-Atomic-Videos-Open-Token": token,
      },
      body: JSON.stringify({ path: file.path }),
    });
    if (!response.ok) throw new Error("The video file could not be opened.");
    const { id } = await response.json();
    if (version !== launchVersion || !window || window.isDestroyed()) return;
    hideService();
    openFileId = id;
    window.webContents.send("playback:open-file-available");
    window.webContents.focus();
  } catch (error) {
    if (version !== launchVersion || !window || window.isDestroyed()) return;
    const name = file.path ? `“${basename(file.path)}”` : "the video file";
    void dialog.showMessageBox(window, {
      type: "error",
      message: `Could not open ${name}`,
      detail: error.code === "ENOENT" ? "The file was not found." : error.message,
    });
  }
}

function registerStreamingIpc() {
  ipcMain.handle("streaming:open", (_event, serviceId) => openService(serviceId));
  ipcMain.handle("streaming:hide", () => hideService());
  ipcMain.handle("streaming:back", () => {
    const contents = activeGuest()?.view.webContents;
    if (contents?.navigationHistory.canGoBack()) contents.navigationHistory.goBack();
  });
  ipcMain.handle("streaming:forward", () => {
    const contents = activeGuest()?.view.webContents;
    if (contents?.navigationHistory.canGoForward()) contents.navigationHistory.goForward();
  });
  ipcMain.handle("streaming:reload", () => activeGuest()?.view.webContents.reload());
  ipcMain.handle("streaming:home", async () => {
    if (!activeService) return;
    await activeGuest()?.view.webContents.loadURL(SERVICES[activeService].home).catch(() => {});
    sendStreamingState();
  });
  ipcMain.on("streaming:set-bounds", (_event, bounds) => {
    const top = Number(bounds?.top);
    if (!Number.isFinite(top) || top < 0) return;
    streamingTop = top;
    applyStreamingBounds();
  });
}

keepAppProfile('ATOMIC Videos', 'Home Theatre');
protocol.registerSchemesAsPrivileged([{
  scheme,
  privileges: { standard: true, secure: true, supportFetchAPI: true, corsEnabled: true, stream: true },
}]);

function startBackend(token) {
  backend = spawn("dotnet", [join(root, "backend/bin/Release/net10.0/Atomic.Videos.Backend.dll")], {
    cwd: root,
    env: {
      ...process.env,
      ATOMIC_VIDEOS_TOKEN: token,
      ATOMIC_VIDEOS_RENDERER: join(root, "dist"),
      ATOMIC_VIDEOS_Video__StreamTempRoot:
        process.env.ATOMIC_VIDEOS_Video__StreamTempRoot ?? join(app.getPath("sessionData"), "streams"),
    },
    stdio: ["pipe", "pipe", "inherit"],
    windowsHide: true,
  });
  backend.stdin.on("error", () => {});

  return new Promise((resolve, reject) => {
    let ready = false;
    const timeout = setTimeout(() => reject(new Error("The .NET backend did not start within 15 seconds.")), 15_000);
    backend.on("error", error => {
      clearTimeout(timeout);
      reject(error);
    });
    backend.on("exit", (code, signal) => {
      clearTimeout(timeout);
      const error = new Error(`The .NET backend exited (${signal ?? code}).`);
      if (!ready) reject(error);
      else if (!quitting) {
        dialog.showErrorBox("ATOMIC Videos backend stopped", error.message);
        app.quit();
      }
    });
    createInterface({ input: backend.stdout }).on("line", line => {
      const match = /^ATOMIC_VIDEOS_READY (http:\/\/127\.0\.0\.1:\d+)$/.exec(line);
      if (!match) {
        console.log(line);
        return;
      }
      clearTimeout(timeout);
      ready = true;
      resolve(match[1]);
    });
  });
}

async function launch() {
  startWidevine();
  const token = randomBytes(32).toString("hex");
  const address = await startBackend(token);

  protocol.handle(scheme, async request => {
    const url = new URL(request.url);
    if (url.host !== "app" || url.username || url.password) return new Response(null, { status: 403 });
    const headers = new Headers({ "X-Atomic-Videos-Token": token });
    for (const name of ["content-type", "range", "if-none-match", "if-modified-since"]) {
      const value = request.headers.get(name);
      if (value !== null) headers.set(name, value);
    }
    try {
      return await fetch(address + url.pathname + url.search, {
        method: request.method,
        headers,
        body: request.body,
        duplex: "half",
        redirect: "error",
        signal: request.signal,
      });
    } catch (error) {
      if (!request.signal.aborted) console.error("ATOMIC Videos backend request failed", error);
      return new Response(null, { status: 503 });
    }
  });

  const canEnterFullscreen = (contents, permission, isMainFrame, url) =>
    permission === "fullscreen" && contents === window?.webContents && isMainFrame &&
    typeof url === "string" && (url === origin || url.startsWith(origin + "/"));
  session.defaultSession.setPermissionCheckHandler((contents, permission, requestingOrigin, details) =>
    canEnterFullscreen(contents, permission, details.isMainFrame, details.requestingUrl ?? requestingOrigin));
  session.defaultSession.setPermissionRequestHandler((contents, permission, callback, details) =>
    callback(canEnterFullscreen(contents, permission, details.isMainFrame, details.requestingUrl)));
  window = new BrowserWindow({
    title: app.getName(),
    icon: join(root, "desktop/atomic-videos.png"),
    width: 1440,
    height: 900,
    minWidth: 640,
    minHeight: 480,
    backgroundColor: chromeBackground,
    autoHideMenuBar: true,
    webPreferences: {
      contextIsolation: true, sandbox: true, nodeIntegration: false,
      autoplayPolicy: "no-user-gesture-required",
      preload: join(root, "desktop/preload.cjs"),
    },
  });
  window.removeMenu();
  window.webContents.on("before-input-event", (event, input) => {
    const reloadModifier = process.platform === "darwin" ? input.meta && !input.control : input.control && !input.meta;
    const reload = input.key.toLowerCase() === "r" && reloadModifier;
    const refresh = input.key === "F5" && !input.control && !input.meta;
    if (input.type === "keyDown" && !input.alt && !input.shift && (reload || refresh)) {
      event.preventDefault();
      if (!input.isAutoRepeat) {
        if (activeService) activeGuest()?.view.webContents.reload();
        else window?.webContents.reload();
      }
    }
  });
  window.webContents.setWindowOpenHandler(() => ({ action: "deny" }));
  window.on("resize", applyStreamingBounds);
  window.on("enter-full-screen", () => {
    if (playbackFullscreenRequested) window.webContents.send("playback:fullscreen-changed", true);
  });
  window.on("leave-full-screen", () => {
    if (!playbackFullscreenRequested) return;
    playbackFullscreenRequested = false;
    window.webContents.send("playback:fullscreen-changed", false);
  });
  window.webContents.on("will-navigate", event => event.preventDefault());
  window.webContents.on("will-frame-navigate", event => event.preventDefault());
  window.on("closed", () => {
    window = undefined;
    activeService = null;
    streamGuests.clear();
  });
  await window.loadURL(origin + "/");
  sendStreamingState();
  handleLaunch = request => { void openRequestedSource(request, address, token); };
  if (pendingLaunch) handleLaunch(pendingLaunch);
  pendingLaunch = null;
}

let pendingLaunch = launchRequest(process.argv);
if (!app.requestSingleInstanceLock({ request: pendingLaunch })) {
  app.quit();
} else {
  app.on("second-instance", (_event, _argv, _cwd, { request } = {}) => {
    if (window?.isMinimized()) window.restore();
    window?.focus();
    if (!request) return;
    if (handleLaunch) handleLaunch(request);
    else pendingLaunch = request;
  });
  app.on("window-all-closed", () => app.quit());
  app.on("will-quit", () => {
    quitting = true;
    backend?.stdin.end();
  });
  registerStreamingIpc();
  ipcMain.handle("playback:take-open-file", event => {
    if (!isPlayerFrame(event)) return null;
    const id = openFileId;
    openFileId = null;
    return id;
  });
  ipcMain.handle("playback:set-fullscreen", (event, fullscreen) => {
    if (isPlayerFrame(event) && typeof fullscreen === "boolean") setPlaybackFullscreen(fullscreen);
  });
  app.whenReady().then(launch).catch(error => {
    dialog.showErrorBox("ATOMIC Videos could not start", error.message);
    app.quit();
  });
}
