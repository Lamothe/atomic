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

## Command line

```sh
atomic-updater check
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
