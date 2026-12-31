# ATOMIC

This repository is the canonical source for the ATOMIC Desktop Environment and its applications. Each project has its own build and run instructions.

## Install ATOMIC RPMs on Fedora

Use the [ATOMIC RPM repository](packaging/README.md) to install the desktop
and only the applications you want. The instructions below are for building
the full suite from source instead.

## Install from Fedora Server

On an x86-64 Fedora Server machine with network access, sign in with the regular account that will use ATOMIC. Install Git if needed, clone this repository over HTTPS — the public repository needs no GitHub key — and run the installer from the checkout.

```sh
sudo dnf install git-core
git clone https://github.com/Lamothe/atomic.git
cd atomic
./install.sh --enable-greeter
```

Reboot when the installer finishes to sign in through the ATOMIC greeter. Use `./install.sh` to install or rebuild the suite while keeping the current boot target and login manager. Use `./install.sh --stage /tmp/atomic-stage` to build a standalone install tree with the prerequisites already available.

The installer builds the current checkout as your user, including local changes, and switches the installed launchers to the completed build under `/usr/local/lib/atomic-suite`. For a full install, it stages the build under `/var/tmp` by default rather than the RAM-backed `/tmp`; set `TMPDIR` to use a different directory. A full install sets ATOMIC Browser as the installing user’s default for HTTP and HTTPS links. It provisions .NET 10, Node.js 24, the Fedora desktop prerequisites, and Slicer's CuraEngine with its printer definitions. The installer also installs RPM Fusion Free and Nonfree. ATOMIC Videos uses FFmpeg with H.264 encoding from RPM Fusion Free if the system is missing that encoder. In the split RPMs, this setup belongs to `atomic-videos` rather than Desktop. Its installed profile reads `settings.local.json` from `${XDG_CONFIG_HOME:-$HOME/.config}/atomic/atomic-videos`.

ATOMIC does not use Python or provision ComfyUI. The Fedora installer does not request Python directly, but Fedora packages such as GTK 4 and libinput can still pull it in as a system dependency. [Set up ComfyUI separately](Applications/ComfyUILauncher/README.md) if you want to use its launcher.

The greeter uses Fedora's `greetd` and PAM. **Ctrl+Alt+Esc** opens the text login from the greeter. From a virtual console or SSH, `sudo systemctl set-default multi-user.target` restores text boot on the next restart. See [ATOMIC login](Desktop/docs/atomic-login.md) for recovery if you already use GDM.

ATOMIC starts the Fedora `lxqt-policykit` agent at login so desktop apps can ask for administrator authorisation. On an existing installation, sign out and back in after upgrading to start the agent.

Open **ATOMIC Updater** to manage installed Fedora and ATOMIC RPM updates. See [ATOMIC Updater](Applications/Updater/README.md) for setup on an existing installation.

The `atomic-desktop` RPM also includes an optional [ATOMIC boot splash](Desktop/docs/boot-splash.md).

## Projects
Suite launchers and desktop-entry IDs use `atomic-<app>` (for example, `atomic-downloader` and `atomic-downloader.desktop`). Keep previous IDs only in compatibility or migration code.


| Project | Source | Purpose |
| --- | --- | --- |
| [ATOMIC Desktop](Desktop/README.md) | `Desktop/` | Wayland desktop environment and compositor |
| [ATOMIC Keyboard](Desktop/README.md#atomic-keyboard) | `Desktop/` | Built-in on-screen keyboard for ATOMIC Desktop |
| [ATOMIC Updater](Applications/Updater/README.md) | `Applications/Updater/` | Fetch, build, and publish updates for the ATOMIC suite |
| [ATOMIC Images](Applications/Images/README.md) | `Applications/Images/` | View images, capture screenshots, and mark them up or redact them |
| [ATOMIC Files](Applications/Files/README.md) | `Applications/Files/` | Native file manager with a folder tree and network share browsing |
| [ATOMIC Terminal](Applications/Terminal/README.md) | `Applications/Terminal/` | Native terminal with tabs and fixed Ptyxis-style defaults |
| [ATOMIC Browser](Applications/Browser/README.md) | `Applications/Browser/` | Chromium browser with built-in tracking protection, site customisations, and local AI browsing |
| [ATOMIC Downloader](Applications/Downloader/README.md) | `Applications/Downloader/` | BitTorrent downloads and transfers |
| [ATOMIC Studio](Applications/Studio/README.md) | `Applications/Studio/` | Audio recording and editing |
| [ATOMIC Piano](Applications/Piano/README.md) | `Applications/Piano/` | Self-paced piano note practice with live microphone feedback |
| [ATOMIC Videos](Applications/Videos/README.md) | `Applications/Videos/` | Local movie and TV playback, plus Netflix and Crunchyroll in embedded Widevine views |
| [ATOMIC Slicer](Applications/Slicer/README.md) | `Applications/Slicer/` | STL layout and G-code export for the Creality Ender-5 Pro |
| [ATOMIC 3D Viewer](Applications/Atomic3dViewer/README.md) | `Applications/Atomic3dViewer/` | 3D model viewing and rendering |
| [ATOMIC ComfyUI Launcher](Applications/ComfyUILauncher/README.md) | `Applications/ComfyUILauncher/` | Starts ComfyUI and opens it in a browser |
| [ATOMIC Home](Applications/Home/README.md) | `Applications/Home/` | IKEA Dirigera controls and automation |
| [ATOMIC Katana](Applications/Katana/README.md) | `Applications/Katana/` | BOSS Katana Artist editor and preset library |

The development launcher expects the checkout at `~/Projects/atomic`. Desktop builds and tests use `Desktop/Atomic.slnx`.

First-party .NET namespaces use `Atomic.Desktop` for the desktop and `Atomic.<App>` for each application, with subnamespaces such as `Atomic.Desktop.Compositor` and `Atomic.Katana.Core`.

The Electron apps share [window chrome](Applications/Shared/WindowChrome/window.mjs). Each app supplies its colours and window settings. On ATOMIC, the library draws minimise and close controls in the app canvas. Native apps such as ATOMIC Terminal and ATOMIC 3D Viewer use the same control layout in their GTK headers. ATOMIC ComfyUI Launcher opens in the user's browser and uses that browser's window controls.
