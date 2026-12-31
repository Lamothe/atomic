# ATOMIC Updater

ATOMIC Updater checks and installs Fedora RPM updates, including the ATOMIC
suite, on this computer and enrolled remotes. It does not manage Flatpaks,
firmware or Fedora release upgrades.

The **Fleet** table is the main view, even when there are no remotes. Under **Manage computers…**,
enter one hostname, SSH alias or IP address per line. Use `user@host` to specify
a login, or configure an alias in `~/.ssh/config`. The list is saved in
`$XDG_CONFIG_HOME/atomic-updater/computers` (by default
`~/.config/atomic-updater/computers`). The management computer appears automatically.

- On launch, Updater checks status and RPM update availability in the background for every computer,
  including the management computer. No selection is needed and nothing is
  installed or restarted. Newly enrolled computers are checked as soon as you
  save. Click **Refresh** to run those checks again for every computer without
  changing the selection. Unreachable computers show the connection error
  instead of checking RPMs.
- For manual actions, tick individual rows or use the checkbox at the top of
  the selection column to select or clear the whole table. Selecting all also
  selects the management computer. Only its restart waits for remote work.
- The **Status** column merges update and connection state: a reachable
  computer shows its pending RPM count (and how many are ATOMIC components),
  **Up to date**, or a failed check, while an unreachable, SSH-failed or
  not-responding computer shows that failure instead. Click a pending count
  to open **Packages** for that computer and see the offered versions,
  repositories and replacements. Routine updates still use **Update** or
  **Update then restart** in Fleet. A failed check never shows as up to date.
  Hover over a warning for the reason. Network reachability is measured through
  SSH, not by ping.
- While **Fleet** is visible, Updater samples CPU, GPU, memory and disk usage
  about every five seconds through the existing SSH connection method (no agent,
  new port or sudo). Disk shows the usage percentage of the fullest filesystem
  among `/`, `/home` and `/var`; hover for mount points and capacities. GPU shows the busiest reporting
  device. A dash means a reading is unavailable, including drivers that do not
  expose GPU utilisation to the normal user. A supported idle GPU shows **0%**.
- **Update** installs Fedora and ATOMIC RPMs live with DNF. Checks and updates
  do not silently skip an unavailable repository. The table rechecks computers
  automatically after successful operations. For this computer, a live update
  also reloads eligible modules in the running ATOMIC session. **Reload modules**
  appears when this computer has no pending RPM updates and can reload newer
  modules into the current session. Fleet does not reload remote modules.
- **Restart** works independently. **Update then restart** restarts a computer
  only if DNF succeeds (including when there was nothing to install). If an
  offline PackageKit update is already prepared on this computer, its row says
  **Restart to install**; select it and use **Restart**. Save open
  work first. Updates start in parallel, including on the management computer
  if selected. Each remote restarts when its own update succeeds, so several
  computers may be offline at the same time. The management computer restarts
  only after the remote operations finish. One failure does not stop the rest
  of the batch. Fleet verifies remote restarts using SSH and a new boot ID. An interrupted or unconfirmed operation is never retried
  automatically. Hover over an error in the table for the reason.

### Search and install packages

Select one computer and click **Packages** to open **Available**, even if that
computer is up to date. Use **Installed** to search its installed RPMs. Search
matches part of a package name against the selected computer’s RPM database or
enabled repositories. Click **Install…** beside an available package to preview
its DNF transaction, including dependencies and replacements. The preview may
download packages but does not install anything. After confirmation, Updater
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

`system`, `--system` and `atomic-updater://system/` are still accepted by older
launchers and open the same Fleet window. The read-only `check` command queries
local PackageKit as before.

```sh
atomic-updater check
atomic-updater fleet
atomic-updater check --json --refresh
```

## Tests

Run the GTK smoke test without downloading updates or restarting the live system:

```sh
GDK_BACKEND=x11 xvfb-run -a dotnet run --project Applications/Updater/tests/Atomic.Updater.Tests
```

To check the real PackageKit service without installing anything:

```sh
dotnet run --project Applications/Updater/tests/Atomic.Updater.Tests -- --check-fedora --refresh
```

To check actual Fleet endpoints without installing or restarting anything:

```sh
dotnet run --project Applications/Updater/tests/Atomic.Updater.Tests -- --check-fleet host1 user@host2
```

To exercise live package searches and a read-only install preview on the local
computer or an SSH endpoint, pass a package which is not already installed:

```sh
dotnet run --project Applications/Updater/tests/Atomic.Updater.Tests -- --check-package-preview local ripgrep
```
