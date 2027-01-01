# ATOMIC Manager

ATOMIC Manager checks and installs Fedora RPM updates, including the ATOMIC
suite, on this computer and enrolled remotes. It does not manage Flatpaks,
firmware or Fedora release upgrades.

The **Fleet** list is the main view, even when there are no remotes. Under **Manage computers…**,
enter one hostname, SSH alias or IP address per line. Use `user@host` to specify
a login, or configure an alias in `~/.ssh/config`. The list is saved in
`$XDG_CONFIG_HOME/atomic-manager/computers` (by default
`~/.config/atomic-manager/computers`). The management computer appears automatically. If the new file does not
exist, Manager reads the previous `atomic-updater/computers` inventory. Saving
writes the new path.

- On launch, Manager checks status and RPM update availability in the background for every computer,
  including the management computer. Nothing is installed or restarted.
  Newly enrolled computers are checked as soon as you save. Use the reload icon in the titlebar
  to run those checks again for every computer. Unreachable computers show
  the connection error instead of checking RPMs.
- Click a computer in the list to show its details on the right: **Status**,
  operating system, CPU, GPU, memory and disk usage, and its action buttons.
  In a narrow window the details take the whole page, with a back button to
  the list, like side tabs.
- **Status** merges update and connection state: a reachable computer shows
  its pending RPM count (and how many are ATOMIC components), **Up to date**,
  or a failed check, while an unreachable, SSH-failed or not-responding
  computer shows that failure instead. The status colours also appear in the
  computer list. The embedded **Packages** section shows offered versions,
  repositories and replacements. Use **Update** in the bottom right, or choose
  **Restart…** or **Update then restart…** from the adjacent menu. A failed check never shows as up
  to date. Hover over a warning for the reason. Network reachability is
  measured through SSH, not by ping.
- While **Fleet** is visible, Manager samples CPU, GPU, memory and disk usage
  about every five seconds through the existing SSH connection method (no agent,
  new port or sudo). Four graphs show up to about two minutes of recent
  samples, with gaps when readings are unavailable. Disk shows the usage percentage of the fullest filesystem
  among `/`, `/home` and `/var`; hover for mount points and capacities. GPU shows the busiest reporting
  device. A dash means a reading is unavailable, including drivers that do not
  expose GPU utilisation to the normal user. A supported idle GPU shows **0%**.
- **Update** installs Fedora and ATOMIC RPMs live with DNF. Checks and updates
  do not silently skip an unavailable repository. The computer is rechecked
  automatically after a successful operation. For this computer, a live update
  also reloads eligible modules in the running ATOMIC session. **Reload modules**
  appears when this computer has no pending RPM updates and can reload newer
  modules into the current session. Fleet does not reload remote modules.
- **Restart** works independently. **Update then restart** restarts the
  displayed computer only if DNF succeeds (including when there was nothing
  to install). If an offline PackageKit update is already prepared on this
  computer, its Status says **Restart to install**; use **Restart** in its
  details. Save open work first. Actions apply to the displayed computer
  only. Fleet verifies remote restarts using SSH and a new boot ID. An
  interrupted or unconfirmed operation is never retried automatically. Hover
  over an error in the details for the reason.

### Search and install packages

Select a computer, then choose **Available** in its **Packages** section,
even if that computer is up to date. Use **Installed** to search
its installed RPMs. Search matches part of a package name against that
computer’s RPM database or
enabled repositories. Click **Install…** beside an available package to preview
its DNF transaction, including dependencies and replacements. The preview may
download packages but does not install anything. After confirmation, Manager
rechecks the transaction, refuses changes to the reviewed plan and only replays
it with signature checking enabled. Installation does not restart the computer.
Package removal and multi-computer installation are not available yet.

Fleet uses the existing OpenSSH configuration and only connects to trusted
SSH host keys. Establish trust interactively before adding a new computer;
Fleet never accepts an unknown or changed key. Remote updates and restarts
require non-interactive sudo for `/usr/bin/dnf` and `/usr/bin/systemctl`
respectively. No remote ATOMIC installation or agent is required. On the
management computer, Fleet uses local passwordless `/usr/bin/dnf` for updates
and the desktop session’s normal authorisation for restart.

## Command line

`system`, `--system` and `atomic-manager://system/` all open the same window.
The launcher also accepts the previous `atomic-updater://system/` address. The read-only `check` command queries
local PackageKit as before.

```sh
atomic-manager check
atomic-manager fleet
atomic-manager check --json --refresh
```

## Tests

Run the GTK smoke test without downloading updates or restarting the live system:

```sh
GDK_BACKEND=x11 xvfb-run -a -s '-screen 0 1600x1000x24' dotnet run --project Applications/Manager/tests/Atomic.Manager.Tests
```

To check the real PackageKit service without installing anything:

```sh
dotnet run --project Applications/Manager/tests/Atomic.Manager.Tests -- --check-fedora --refresh
```

To check actual Fleet endpoints without installing or restarting anything:

```sh
dotnet run --project Applications/Manager/tests/Atomic.Manager.Tests -- --check-fleet host1 user@host2
```

To exercise live package searches and a read-only install preview on the local
computer or an SSH endpoint, pass a package which is not already installed:

```sh
dotnet run --project Applications/Manager/tests/Atomic.Manager.Tests -- --check-package-preview local ripgrep
```
