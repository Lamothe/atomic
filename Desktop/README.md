# ATOMIC Desktop Environment

A heavily opinionated desktop environment, including its own compositor /
display server, written in C# on .NET 10. The point is to learn how desktop
environments and display servers actually work by building one, from the wire
protocol up.

ATOMIC has its own managed Wayland implementation and talks to the
machine through the usual Linux graphics/input ABI seams:

- **DRM/KMS** (kernel) — modesetting, page flips, scanout
- **Mesa** (GBM/EGL, GL or Vulkan) — GPU buffers and rendering, measured by
  `tools/Atomic.GpuProbe`; the compositor itself still renders on the CPU
- **evdev** (kernel) — input devices, read directly (no libinput)

See `docs/architecture.md` for the layer map, the wire-format facts the codec
is built on.

## Design stance

Opinionated by design: almost no configurable settings. Defaults are chosen
and hardcoded; launcher configuration is a small exception for machines with
different installed applications.

## Features

- Floating dock with pinned launchers, running app icons, and live taskbar reload.
- Dashboard with local app search, audio, display settings, and session controls.
- Normal app windows open maximised; dialogs, popups and fixed-size utility windows are not maximised.
  Fullscreen and Alt+Tab are also supported.
- Wayland clipboard and drag and drop, region screenshots, and notifications.
- X11 app support through rootless XWayland, including Steam, when the helper is installed.

## Layout

```
src/Atomic.Protocol/          Wayland wire format + protocol description (embedded wayland.xml)
src/Atomic.Transport/         unix sockets, recvmsg/sendmsg, SCM_RIGHTS descriptor passing
src/Atomic.Server/            display server: sessions, object maps, dispatch, globals
src/Atomic.Drm/               DRM/KMS interop: devices, connectors, modes, dumb buffers, flips
src/Atomic.Compositor/        entry point: scanout loop, desktop background, --probe
scripts/                       login session registration, session wrapper, and the `atomic` VT launcher
tests/Atomic.Protocol.Tests/  unit tests, including golden wire bytes
tests/Atomic.Server.Tests/    transport + end-to-end handshake tests
tests/Atomic.Drm.Tests/       kernel ABI golden layouts, ioctl codes, event parsing
tests/Atomic.Compositor.Tests/shell chrome, input and flip matching
docs/architecture.md           design notes and roadmap
```

## Build & test

```sh
dotnet build
dotnet test tests/Atomic.Protocol.Tests/Atomic.Protocol.Tests.csproj
dotnet test tests/Atomic.Server.Tests/Atomic.Server.Tests.csproj
dotnet test tests/Atomic.Drm.Tests/Atomic.Drm.Tests.csproj
dotnet test tests/Atomic.Input.Tests/Atomic.Input.Tests.csproj
dotnet test tests/Atomic.Control.Tests/Atomic.Control.Tests.csproj
dotnet test tests/Atomic.Compositor.Tests/Atomic.Compositor.Tests.csproj
```

Note: `dotnet test` run against the `.slnx` at the repo root currently no-ops
(SDK 10.0.112) — invoke the test project directly as shown above.

Golden-byte tests assume a little-endian host (the wire format is native
byte order; ATOMIC targets x86_64/ARM64).

## Running ATOMIC

Two entry points, both running the same build.

See [ATOMIC login](docs/atomic-login.md) to use the native ATOMIC login screen with greetd. Press **Super+L** to lock a running ATOMIC session, or see [ATOMIC desktop lock](docs/desktop-lock.md) for boot-time locking.

### As a login session (the normal way)

`scripts/install-session.sh` publishes ATOMIC and registers it as a Wayland
session (`/usr/share/wayland-sessions/atomic.desktop` plus a wrapper in
`/usr/local/bin`), so "ATOMIC" appears in the login screen's session list
alongside GNOME. It needs sudo once; day-to-day updates do not
(`scripts/deploy.sh`, then restart). Run `deploy.sh` from
`~/Projects/atomic/Desktop`, the source directory both launchers use. If the installed
login launcher or session entry differs from the repository, `deploy.sh`
warns: refresh the registration with `scripts/install-session.sh` (which
requires sudo). Otherwise the login screen may continue to start an older
build.

On Fedora, the session installer installs `lxqt-policykit` and its Qt Wayland
support. ATOMIC starts the agent at login for administrator authorisation
prompts. If you only updated the desktop build, install those packages before
signing out and back in.

With GDM, pick **ATOMIC** from the session menu. A greetd setup can use
[the desktop greeter](docs/login-and-pin.md) with a PIN or password.

For X11 apps such as Steam, install `xwayland-satellite` 0.8.3 or later and
Xwayland. On Fedora, `sudo dnf install xwayland-satellite` installs both.
ATOMIC starts the bridge on login and gives apps launched from ATOMIC the
credentials for that desktop. The bridge uses GPU rendering when available.

### From a VT, alongside a running session (the dev way)

The seat is single-occupancy: two compositors steal each other's input
devices and the keyboard dies. To try the desktop without disturbing your
session, switch to a spare VT (`Ctrl+Alt+F3`), log in, and run:

```sh
atomic
```

That is `scripts/atomic-dev.sh`, installed to `~/.local/bin` by
`scripts/deploy.sh`. It stops any previous instance first — two compositors
on one seat steal each other's input devices and the keyboard dies — then
runs the freshly published build, logging to `/tmp/atomic.log`.

To try GPU-rendered Wayland clients on the VT build, run `ATOMIC_DMABUF=1 atomic`.
ATOMIC advertises DMA-BUF after verifying EGL import and readback on the
display GPU. It continues accepting shared-memory buffers. GPU client frames
are copied back to the CPU for compositing and scanout.

Use `ATOMIC_GPU_COMPOSITING=1 atomic` to try compositing opaque DMA-BUF windows
into GPU-backed scanout buffers. ATOMIC uses the software compositor for
unsupported buffers, overlapping software content, and shell overlays such as
Quick Settings and screenshots. A rejected GPU flip falls back to software.

For a development session with live code updates, run `ATOMIC_DMABUF=1 atomic --live`
from the VT. This uses the .NET 10 SDK. Saving a supported C# edit
updates the running compositor and redraws the desktop. The watcher covers
the dock, Quick Settings, screenshot tool, renderer and their shared code.
If the .NET 10 watcher requires a restart for an edit, ATOMIC keeps running
and the watcher pauses live updates until the next launch. Build and reload
messages are in `/tmp/atomic.log`.

### Reload desktop modules in an installed session

In **ATOMIC Manager**, choose **Reload modules** when newer desktop modules
are ready and no RPM update is actionable. After a live RPM update, Updater
tries to reload any newer modules the current session can load. These reloads
leave open applications and keyboard focus in place. When a full ATOMIC RPM
replaces the release the session is running, sign out and back in to use it.
The clock’s right-click menu also offers **Reload Taskbar**.

From the repository root, run `dotnet run --project tools/Atomic.Driver -- modules`
to compare the active and installed build IDs on the current desktop. Run
`dotnet run --project tools/Atomic.Driver -- reload taskbar` to reload the
taskbar. Use `reload dashboard` for all dashboard widgets, or use a widget ID
such as `reload dashboard-calendar` to reload just that widget.

Use `scripts/deploy.sh --window-chrome` to publish title-bar drawing, button
placement and hit targets. Choose **Reload modules** in
ATOMIC Manager, or run `dotnet run --project tools/Atomic.Driver -- reload window-chrome`.
The current windows keep their geometry and focus. Wayland decoration
negotiation, title-bar menu behaviour and the tiling layout still require a
compositor update.

Use `scripts/deploy.sh --taskbar` for taskbar changes and
`scripts/deploy.sh --dashboard` for dashboard widget changes. Reload the changed
modules after publishing. Changes to shared compositor code use a
full publish and a new login.

### What you get

ATOMIC drives a connected monitor through Linux DRM/KMS. It uses the
saved GNOME primary output and mode when available, or the first usable
output at its preferred mode.

Independent desktops are currently limited to a Sony and Dell pair on
the same GPU. Mouse Forward selects the first desktop and Back selects
the second. Each keeps its own windows, pointer, and keyboard focus.

Displays blank after five minutes of inactivity unless an application
inhibits blanking. Supported BRAVIA displays can also use Simple IP Control
for standby and wake with `gnome-bravia-screensaver.config` in
`$XDG_CONFIG_HOME` (defaults to `~/.config`). On wake the display can come
back on a different picture mode (Vivid, for example); when the config's
`BraviaSettings` include `PreSharedKey`, ATOMIC checks the picture mode over
the display's HTTP API and restores **Game** if needed. Set the same key as
the display's IP-control pre-shared key (Settings, Network & Internet, Home
network, IP control, Authentication = Pre-Shared Key). Without a
`PreSharedKey`, wake leaves the picture mode as the display chose it.

Hover over the taskbar clock to see the full date. Tap Super or click the
clock to open or close the Dashboard. Start typing to search installed apps
by name or launcher ID. Use the arrow keys and Enter, or click a result to
launch it. Escape clears the search before closing the Dashboard. Right-click
an app and choose **Add to taskbar** to pin it.

In the Dashboard’s **Display** section, choose the resolution and refresh rate or set
**Desktop scale**. Scale applies to the whole desktop on that display, including
application windows. Select **100%**, **125%**, **150%**, **200%** or **300%**.
Scale changes take effect immediately and are saved per machine and display
connector. A resolution or refresh rate change still takes effect at the next
login. Without a saved choice, ATOMIC picks an initial scale from the display's
DPI and resolution. Output and microphone
controls are in the separate **Audio** section. On smaller screens, **Display**
and **Audio** each have their own tab. For updates, open **ATOMIC Manager**.

The taskbar stays visible, with power buttons in the Dashboard footer.
Alt+F4 closes a window, Alt+Tab switches windows and Super+Esc quits.

### ATOMIC Keyboard

Open **ATOMIC Keyboard** from the Dashboard’s Applications grid or search for
**keyboard** and press **Enter**. To keep a shortcut on the taskbar, right-click
**Keyboard** in the Dashboard and choose **Add to taskbar**. Click the pin or
press **Super+K** to toggle the keyboard; you can also select **×** to hide it.
Select a field in the app you want to type into; tapping ATOMIC Keyboard's keys
leaves that field focused. **Shift**, **Ctrl** and **Alt** apply to the next key
you tap.
The layout is US QWERTY, matching the desktop's physical keymap.

### Touchscreen

Native Wayland apps receive touch directly. In ordinary scrollable views,
swipe with one finger to scroll and tap to activate an item; specialised
controls can handle the gesture themselves. For example, the Piano roll
scrubs with one finger and the on-screen keys can receive separate contacts.

The desktop shell and apps using pointer compatibility (including XWayland)
keep tap-to-click, hold-and-lift for right-click and one-finger drag. With a
multi-touch screen, place two fingers before moving them to scroll in that
mode. Touch hides the mouse cursor until you use the mouse or touchpad again.
The greeter keypad responds as soon as you touch it.

### Taskbar audio

Click the speaker to open the volume slider above it. Scroll over the speaker
icon to adjust the volume in 5% steps. Its sound waves reflect the volume,
and it shows a cross when muted. The down arrow beside the slider opens
the device list over the panel without moving the slider. The Dashboard has
the same dropdown next to each speaker and microphone slider. Neither panel has
a mute button; the Taskbar popup contains no microphone controls.

### Local weather

The taskbar shows Amaroo’s current temperature in Celsius and a conditions
icon next to the clock. Hover to see the conditions and today’s minimum and
maximum; click to open the Bureau of Meteorology forecast for Canberra.
The taskbar refreshes its data from [Open-Meteo](https://open-meteo.com/).

### Customising pinned launchers

Drag an icon to reorder it within the pinned or running group. Right-click a
running app with a desktop entry and choose **Pin to taskbar**. ATOMIC saves
pin changes and the pinned order to the machine's launcher list.

Create `~/.config/atomic/launchers.json` (or `$XDG_CONFIG_HOME/atomic/launchers.json`
if `XDG_CONFIG_HOME` is absolute) with an ordered JSON array of desktop-file IDs:

```json
[
  "com.google.Chrome.desktop",
  ["org.mozilla.firefox.desktop", "firefox.desktop"],
  "org.gnome.Nautilus.desktop"
]
```

An inner array lists alternatives for one launcher. ATOMIC searches user and
system application directories in priority order, choosing the first existing
candidate within each directory; missing or unusable apps are skipped. IDs are
`.desktop` basenames, not commands or paths. `org.atomic.Keyboard.desktop`
identifies the built-in Keyboard and does not require a file. Chrome retains its
display and profile handling. An empty array removes all pins. Without a file, ATOMIC uses
its built-in launchers; an invalid file is logged and also falls back to those
defaults. At most 32 launchers and 16 alternatives per launcher are accepted.
Pins that do not fit on the taskbar are not shown; keep the list short enough
for the display. Windows without a visible pin use their app icon or a
generic window icon on the taskbar.

For different settings on computers sharing a home directory, use
`launchers.<hostname>.json`, for example `launchers.workstation.json`. If present,
the hostname-specific file takes precedence over `launchers.json`; otherwise
the shared file is used. The hostname is the output of `hostname`. Changes take
effect when ATOMIC next starts; editing the file does not reload it live.

The ChatGPT launcher uses the installed application's normal profile and
connects to Wayland.

To start an app automatically, right-click its Dashboard icon (or its pinned
Taskbar icon) and choose **Start at Login**. Select it again to turn it off.
The two menus share the same per-machine setting. The app launches once on the
primary desktop after ATOMIC starts, even if it isn't pinned.

In the Taskbar menu, **Start in Fullscreen** opens new windows for that app
without the ATOMIC title bar. It applies whether you open the app manually
or use **Start at Login**. These settings are independent and off by default.
Move the pointer to the top edge of the screen to reveal two round buttons.
Hover over either for its label: **Exit Fullscreen** restores the current window,
and **Quit** asks the app to close as it would from the dock menu. You can also
leave fullscreen with **Super+F11** or **Exit Fullscreen** in the app's dock menu.
None of these changes the launch setting.
App-drawn controls depend on the app; ATOMIC Piano hides its own header too.
This is fullscreen, not a restricted kiosk session.

Right-click a window's title bar and choose **Tile Left** or **Tile Right** to
tile it, or **Enter Fullscreen** to hide the title bar and use the whole screen.
When the window is tiled, the menu also offers **Restore Full Width**. If an
app draws its own title bar and does not open the window menu, use the app's
dock menu for tiling, or **Super+Left** / **Super+Right**. Press the same
shortcut again to restore full width. **Super+F11** toggles fullscreen.

On two screens, right-click a dock icon on the destination screen and choose
**Move to This Screen**. ATOMIC moves the most recently raised matching window
from the other screen and gives it keyboard focus. Related dialogs follow it.

The pinned Chrome launcher lets Chrome choose its display backend and checks
profile ownership before each launch. Chrome uses the regular profile on the
primary screen when it is available. Flatpak Chrome uses the persistent
`atomic-user-data` profile on the second screen.
The profiles retain their own sign-ins and bookmarks. ATOMIC matches Flatpak's
sandbox-local lock PID to the running browser and checks that it owns the same
profile. Chrome recovers orphaned locks at startup. ATOMIC logs launches it
defers because an owner is still present or cannot be verified.
When the selected Chrome desktop entry uses an opaque wrapper, ATOMIC uses a
verified `com.google.Chrome.desktop` Flatpak command for execution if available,
while retaining the selected entry's name, icon and window matching. Wrapper
arguments and settings are not carried across. Explicit `--user-data-dir`
overrides are respected; if no suitable Flatpak entry exists, opaque wrappers
retain their own behaviour. Flatpak environment or filesystem overrides and
Chrome configurations hidden inside wrappers cannot be reliably inspected. The lock check is
best-effort and subject to races if Chrome starts or stops concurrently; it does
not remove locks, copy profiles or terminate processes.

Recovery if anything goes wrong: `Ctrl+Alt+F3`, log in,
`pkill -f Atomic.Compositor`, or simply pick GNOME at the next login
screen — it is always offered.

## Probe

```sh
dotnet run --project src/Atomic.Compositor -- --probe
```

Prints each card's driver, capabilities, connectors, encoders and modes, and
tests dumb-buffer allocation, and reports which output ATOMIC would select.
Connector queries use cached state without forcing a reprobe. Opening a card can acquire DRM master if no compositor owns it;
this diagnostic does not modeset or take input devices.

## Real-client check

Run the compositor and point any Wayland client at it (the compositor prints
its socket name — it takes the first free `wayland-N`, since another session's
compositor may already own `wayland-0`):

```sh
dotnet run --project src/Atomic.Compositor -- wayland-1
WAYLAND_DISPLAY=wayland-1 wayland-info
```

(`wayland-info` comes from the `wayland-utils` package.)

## Screenshots

Press **Print Screen** to freeze the display. Drag over the dimmed image
and release to capture that area from the original frame. Press **Esc** or
right-click to cancel. **Shift+Print Screen** captures the entire display.
The PNG is copied to the Wayland clipboard and saved in the Pictures folder's
`Screenshots` subdirectory, without the pointer or selection overlay.

To highlight or redact before saving, use [ATOMIC Images](../Applications/Images/README.md). Its Capture menu opens the screenshot in memory without saving or copying the original.

## Audio

Open Quick Settings from the dock clock. **Audio output** shows the active
playback device. Select it to see the available devices and switch outputs.
The device picker uses PipeWire’s `pw-dump` and WirePlumber’s `wpctl`.
The hardware volume up, volume down and mute keys control the default
output. Volume steps by five percentage points.

## Frame timing

ATOMIC records frame timing automatically in `/tmp/atomic.log` when run
from a VT. Each sample covers 120 flips while the same app had keyboard
focus. It reports the wall-clock time, flip rate, render times, flip and
callback time, time between frames, and pixels repainted. A focus change
or a pause longer than a second starts a fresh sample. Flip rate measures
ATOMIC's output and includes time spent waiting for new content. Compare it
with the video's own frame rate and dropped-frame count.


## Smoke client

`tools/Atomic.SmokeClient` is a dependency-free Wayland client that draws an
animated window (gradient + moving bar) into an shm buffer, paced by frame
callbacks. Point it at a running ATOMIC to put a real client window on the
scanout:

```sh
dotnet run --project tools/Atomic.SmokeClient -- wayland-1
```

## Cursor theme

The Desktop RPM includes **Atomic Orbit**, a cursor theme based on the ATOMIC
boot logo. Its translucent mark has a steady click point at the nucleus. A
blue electron follows an orbital line while ATOMIC launches an app or a
client requests a wait or progress cursor. Resize, move and text cursors keep
their conventional shapes.

To try it, select the theme and sign out and back into ATOMIC. To switch back,
set the theme to the name returned by the first command instead.

```sh
gsettings get org.gnome.desktop.interface cursor-theme
gsettings set org.gnome.desktop.interface cursor-theme Atomic-Orbit
```

To generate a local copy and 48 px previews (including the animation frames),
run from `Desktop/`. Omit `--orbit` to generate the older `Atomic-Ring-Glass`
theme instead. Pass a directory after `--orbit` to write it elsewhere.

```sh
dotnet run --project tools/Atomic.CursorLab -- --orbit
cc -O2 -o /tmp/cursor-check tools/Atomic.CursorLab/check.c -ldl
/tmp/cursor-check "${XDG_DATA_HOME:-$HOME/.local/share}/icons/Atomic-Orbit" --orbit
```

The generator embeds a coverage mask exported from `atomic-mark.svg`, the
ATOMIC Register boot mark. If the source artwork changes, regenerate the mask
from `tools/Atomic.CursorLab/` and check the electron track against the result:

```sh
magick -background none atomic-mark.svg -resize 432x432 -gravity center \
    -extent 432x432 -alpha extract -strip -depth 8 -define png:color-type=0 atomic-mark-mask.png
```


## Google Drive

Open **Google Drive** from the Files sidebar or the app launcher. The Desktop
session runs the Drive service, keeps sign-in grants in the system keyring,
and exposes no filesystem mount. Browser may only [sync bookmark replicas](../Applications/Browser/README.md#bookmarks)
with the original per-file grant. Files can separately request read-only
access to browse My Drive; this does not widen Browser’s access. See the
[Google Cloud setup and file operations](../Applications/Files/README.md#google-drive-without-a-mount).

After an RPM update, the Drive worker reads the installed release recorded by
the completed transaction. It finishes admitted requests and restarts from that
release without restarting the compositor or removing the saved sign-in. Apps
left running from a superseded release may need to be closed and reopened.
The worker still accepts only matching executables for its own release.
