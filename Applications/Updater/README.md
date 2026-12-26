# ATOMIC Updater

ATOMIC Updater checks and installs Fedora RPM updates, including the ATOMIC
suite, through Fedora’s PackageKit service. It does not manage Flatpaks,
firmware or Fedora release upgrades.

- Expand an available package to read its update notes, where provided by the
  repository. The `atomic-desktop` package's **What’s new** section shows
  recent source changes published with the offered build.
- **Update** downloads the packages and schedules their installation for the
  next restart. To restart immediately after downloading, choose
  **Update & Restart…** from the drop-up. Save your work first; there is no
  further confirmation. Fedora installs the updates before sign-in.
- **Last update** shows the latest offline installation result recorded by
  PackageKit. Expand it for the versions PackageKit reports installing, or for
  the error it reported. This is not a history of updates installed directly
  through DNF.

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
