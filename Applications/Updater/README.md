# ATOMIC Updater

ATOMIC Updater is a Fedora desktop app for building and publishing ATOMIC from the canonical repository. It uses GTK 4 and libadwaita.

## Install and run

On an existing ATOMIC machine, register the updater for your account from the repository root:

```sh
python3 -B Applications/Updater/atomic_updater.py install-launcher
```

Open **ATOMIC Updater** from the application menu. It is also included in new suite installations. The updater requires Fedora's `python3-gobject`, `gtk4`, `libadwaita`, Git, and `desktop-file-utils`. Install the suite prerequisites before building applications.

**Check for Updates** fetches the latest commit from `Lamothe/atomic` on `main`. Choose individual targets or use **Select All**. **Update Selected** fetches the source, builds the selected targets and publishes them to your account. Use **Activity** to follow the build output. The app uses your existing GitHub SSH access.

Reopen running apps after an update. For Desktop, sign out and back in after publishing. Older user installs and the VT launcher use `~/Projects/atomic/Desktop/build/atomic`. Suite installs with the current login wrapper load the published Desktop from your user data directory. To enable that support on an older system-wide suite install, run the current suite installer once.

The updater fetches and builds from an isolated snapshot that excludes local source changes. Fedora package maintenance runs through the existing system tools. Releases and build metadata live under `${XDG_DATA_HOME:-$HOME/.local/share}/atomic/updater`. The updater retains prior builds so apps already running can continue using their files. The existing ATOMIC release and compositor launchers keep their current destinations if a build fails before publishing.

## Command line

Run the launcher with arguments to use the same workflow from a terminal:

```sh
python3 -B Applications/Updater/atomic_updater.py list
python3 -B Applications/Updater/atomic_updater.py check
python3 -B Applications/Updater/atomic_updater.py update files browser
python3 -B Applications/Updater/atomic_updater.py update --all
```

Use `--remote` and `--branch` before the command when testing against a different trusted Git repository or ref. Updates run the build recipes associated with the fetched source.
