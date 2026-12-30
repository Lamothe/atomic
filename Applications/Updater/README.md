# ATOMIC Updater

ATOMIC Updater checks and installs Fedora RPM updates, including the ATOMIC
suite, through Fedora’s PackageKit service. It does not manage Flatpaks,
firmware or Fedora release upgrades.

- Expand an available package to read its update notes, where provided by the
  repository. The `atomic-desktop` package's **What’s new** section shows
  recent source changes published with the offered build.
- **Update** installs packages that do not require a system restart. When it
  finishes, Updater reloads any newer desktop modules available to the running
  ATOMIC session. If the session is still running a superseded ATOMIC release,
  Updater does not offer module reloads into it. It cannot tell whether any
  session code changed, so it makes no claim that signing in would finish
  an update.
- **Reload modules** appears when reloadable desktop modules are pending and
  no actionable RPM updates remain. It does not install packages or sign you out.
- **Update & Restart** is offered whenever updates are available — beside
  **Update**, or as the only update action when a restart is required or
  updates have already been downloaded for offline installation. It downloads
  the packages, then requests a restart to install them offline before
  sign-in. Save your work before choosing this action.
- **Last update** shows the most recent package update recorded in DNF
  history, however it was installed (by Updater live or offline, or directly
  with DNF). Expand it for the versions installed, or for the recorded
  failure. If DNF history is unavailable, it falls back to the latest
  offline installation result recorded by PackageKit.

## Fleet

Open **Fleet** to check or manage other Fedora computers. Under **Manage computers…**,
enter one hostname, SSH alias or IP address per line. Use `user@host` to specify
a login, or configure an alias in `~/.ssh/config`. The list is saved in
`$XDG_CONFIG_HOME/atomic-updater/computers` (by default
`~/.config/atomic-updater/computers`). The management computer appears automatically.

- If any remotes are enrolled, Updater opens on **Fleet**. On launch it checks
  status and RPM update availability in the background for every computer,
  including the management computer. No selection is needed and nothing is
  installed or restarted. Newly enrolled computers are checked as soon as you
  save. Click **Refresh** to run those checks again for every computer without
  changing the selection. Unreachable computers show the connection error
  instead of checking RPMs.
- For manual actions, tick individual rows or use the checkbox at the top of
  the selection column to select or clear the whole table. Selecting all also
  selects the management computer, which always goes last.
- The **Updates** column shows update availability with the installed ATOMIC
  Desktop version underneath. A failed check never shows as up to date. **Access**
  flags unavailable passwordless sudo; SSH failures appear under **Connection**.
  Hover over a warning for the reason. Network reachability is measured through
  SSH, not by ping.
- While **Fleet** is visible, Updater samples CPU, GPU, memory and disk usage
  about every five seconds through the existing SSH connection method (no agent,
  new port or sudo). Disk shows the fullest filesystem among `/`, `/boot`, `/home`
  and `/var`; hover for individual capacities. GPU shows the busiest reporting
  device. A dash means a reading is unavailable, including drivers that do not
  expose GPU utilisation to the normal user. A supported idle GPU shows **0%**.
- **Update** installs Fedora and ATOMIC RPMs live with DNF. Checks and updates
  do not silently skip an unavailable repository. The table rechecks computers
  automatically after successful operations. Use **This Computer** for local
  PackageKit offline updates or desktop module reloads. Fleet does not reload
  desktop modules.
- **Restart** works independently. **Update then restart** restarts a computer
  only if DNF succeeds (including when there was nothing to install). Save open
  work first. Changes run one computer at a time; one failure does not stop the
  rest of the batch. Fleet verifies remote restarts by waiting for SSH and a
  new boot ID. An interrupted or unconfirmed operation is never retried
  automatically. Hover over an error in the table for the reason.

Fleet uses the existing OpenSSH configuration and only connects to trusted
SSH host keys. Establish trust interactively before adding a new computer;
Fleet never accepts an unknown or changed key. Remote updates and restarts
require non-interactive sudo for `/usr/bin/dnf` and `/usr/bin/systemctl`
respectively. No remote ATOMIC installation or agent is required. On the
management computer, Fleet uses local passwordless `/usr/bin/dnf` for updates
and the desktop session’s normal authorisation for restart.

## Command line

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
