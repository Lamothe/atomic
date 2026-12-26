# ATOMIC Updater

ATOMIC Updater installs Fedora RPM updates and builds ATOMIC from the canonical repository. It uses GTK 4 and libadwaita.

## Install and run

If your installed updater still uses the legacy workflow, update the checkout and run the command below once. Then reopen Updater to build the rest of the suite.

On an existing ATOMIC machine, register the updater for your account from the repository root:

```sh
dotnet run --project Applications/Updater/src/Atomic.Updater -- Applications/Updater install-launcher
```

Open **ATOMIC Updater** from the application menu. It is also included in new suite installations. The updater window uses C# on .NET 10 with GTK 4 and libadwaita. The build workflow uses Git and `desktop-file-utils`. Install the suite prerequisites before building applications.

## System tab

Review available Fedora RPM updates and choose **Update** to download them and schedule them for the next restart, whenever that happens. To install them immediately instead, use the drop-up next to **Update** and choose **Update & Restart…** (save your work first — there is intentionally no further confirmation). Updater downloads the packages and immediately restarts; Fedora installs them outside the desktop session during that restart — before sign-in, so greeter and compositor updates apply cleanly with no separate logout step. This tab requires Fedora’s PackageKit service (included in the suite prerequisites) and does not handle Flatpaks, firmware or Fedora release upgrades.

## ATOMIC tab

Updater checks `Lamothe/atomic` on `main` when it opens. **What’s new** shows commits from the installed source revision to the build offered by **Build and Install**. After a successful install, the list is shown as **Recently installed changes** and the install button is hidden. Expand a commit to read its full message when it has one. For a suite with mixed versions, commits are labelled with the components whose installed builds they affect. Updater calls out builds whose source revision is unavailable and local builds that the update will replace. Use **Activity** to follow the build output. The repository is public, so the app fetches over HTTPS and needs no GitHub key.

Expand **Desktop Modules** in the **ATOMIC** tab to reload the taskbar, window chrome, or individual Dashboard widgets without ending your session. The section opens and refreshes after a successful ATOMIC install. Choose **Reload** on a module marked **Reload available**, or choose **Reload All Available** when more than one is ready. Use the refresh button after publishing module files separately.

Reopen running apps after an update. In an ATOMIC session, choose **Log Out…** after a successful install and sign back in to load the new Desktop, or choose **Later** to keep working. Save your work before confirming. No reboot is needed, and Updater does not change the system greeter or login manager. Older user installs and the VT launcher use `~/Projects/atomic/Desktop/build/atomic`. Suite installs with the current login wrapper load the published Desktop from your user data directory. To enable that support on an older system-wide suite install, run the current suite installer once.

If a fetched build uses a newer workflow version than the installed Updater understands, Updater installs the fetched Updater first and restarts the update with it, rather than refusing to update. The ATOMIC tab fetches and builds from an isolated snapshot that excludes local source changes. Releases and build metadata live under `${XDG_DATA_HOME:-$HOME/.local/share}/atomic/updater`. The updater retains the current and previous builds so apps already running can continue using their files, then removes older releases and build sets. The existing ATOMIC release and compositor launchers keep their current destinations if a build fails before publishing.

## Command line

Run the launcher with arguments to use the same workflow from a terminal:

```sh
atomic-updater list
atomic-updater check
atomic-updater update --all
```

Use `--remote` and `--branch` before the command when testing against a different trusted Git repository or ref. Updates run the build recipes associated with the fetched source.

## UI tests

Run the GTK smoke test without fetching, building or logging out of the live desktop:

```sh
GDK_BACKEND=x11 xvfb-run -a dotnet run --project Applications/Updater/tests/Atomic.Updater.Tests
```

Run `Applications/Updater/tests/verify-workflow.sh` from the repository root to check fetching,
publishing and release retention against a temporary local Git repository.
