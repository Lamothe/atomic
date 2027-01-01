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
  automatically after a successful operation. You can switch computers and
  start more updates while one is running. Progress and results stay with
  their computer. The local restart action is unavailable while remote
  operations are running. For this computer, a live update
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

### List, install and remove packages

The **Packages** section opens **Installed** by default, or **Updates** when the
selected computer has pending updates. A tab you select stays selected for that
computer during the session. **Installed** lists every installed RPM; type part
of a package name to filter the list. Use
**Remove…** to review the exact RPM and any dependent packages DNF would
remove, then confirm. DNF’s protected-package rules still apply, and unused
dependencies are not automatically removed.

Use **Available** to search enabled repositories for a package to install.
Click **Install…** to preview the DNF transaction, including dependencies and
replacements. The preview may download packages but does not install anything.
Manager rechecks the transaction before applying it, refuses changes to the
reviewed plan, and verifies signatures for installs. Installs and removals
apply only to the selected computer and do not restart it.

Fleet uses the existing OpenSSH configuration and only connects to trusted
SSH host keys. Establish trust interactively before adding a new computer;
Fleet never accepts an unknown or changed key. Remote updates and restarts
require non-interactive sudo for `/usr/bin/dnf` and `/usr/bin/systemctl`
respectively. No remote ATOMIC installation or agent is required. On the
management computer, Fleet uses local passwordless `/usr/bin/dnf` for updates
and the desktop session’s normal authorisation for restart.

## Nightly fleet updates

On the management computer, enable unattended updates with
`atomic-manager --enable-nightly-updates`. Add **ATOMIC Manager** to the ATOMIC
Desktop startup apps. It opens without a window at login; on another desktop,
use `atomic-manager --start-hidden` as the login command. Closing the window
leaves Manager running. Open it from the app menu to show it again. Use
`atomic-manager --quit` to exit when idle, or `--disable-nightly-updates` to
prevent future scheduled runs without quitting.

At 4 am in the management computer’s local time, Manager updates the enrolled
computers and the management computer. Manager must be running and the
management computer must be awake. It can start up to five minutes late but
won’t catch up during the day. Sleeping, unreachable or busy computers are
skipped or reported in the log; they are not woken or retried that day.

A successful update is followed by `dnf needs-restarting --json`. Only a valid
positive recommendation triggers a restart. The management computer restarts
last, and only without an authentication prompt or overriding restart
inhibitors. An existing prepared or scheduled offline update is not run by the
nightly job. Install `dnf5-plugins` on the managed computers for reboot checks.
A computer with `/etc/cron.d/daily-system-updates` is skipped until the old
job is moved out of `/etc/cron.d`.

Per-day logs are saved under `$XDG_STATE_HOME/atomic-manager/nightly` (normally
`~/.local/state/atomic-manager/nightly`).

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

To preview a real removal without applying it, choose an installed package:

```sh
dotnet run --project Applications/Manager/tests/Atomic.Manager.Tests -- --check-removal-preview local 7zip
```
