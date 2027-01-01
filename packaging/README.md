# ATOMIC RPMs for Fedora

ATOMIC uses one source checkout and publishes one signed release containing
separate RPMs. Install `atomic-desktop` for the Wayland compositor, shell
modules, greeter, on-screen keyboard and desktop services. Choose the apps
separately; there is no all-apps metapackage. An app does not install the
desktop automatically, although some features need an ATOMIC session.

## Fresh install

On x86-64 Fedora 45, install the repository configuration and choose the
packages to install. For example:

```bash
curl -fsSLo /tmp/atomic.repo https://lamothe.github.io/atomic/atomic.repo
sudo install -m 644 /tmp/atomic.repo /etc/yum.repos.d/atomic.repo
sudo dnf install atomic-desktop atomic-files atomic-browser
```

A desktop-only installation is `sudo dnf install atomic-desktop`. Installing
the Desktop RPM does not select the greeter, change the default boot target,
or select the [ATOMIC Register splash](../Desktop/docs/boot-splash.md).
`install.sh` remains a separate, full-suite build-from-source path; do not
use it to manage an RPM installation.

`atomic-electron` is installed automatically for the apps that share it. Videos
has its own runtime and owns `atomic-videos-ffmpeg.service`: that service
checks for H.264 encoding and installs the RPM Fusion FFmpeg if needed. It
starts after a live transaction or on the next boot and retries failures
(`journalctl -u atomic-videos-ffmpeg`). Mask that service to opt out. Removing
Videos stops and disables the service but does not switch back to Fedora's
FFmpeg. The ATOMIC support repository provides vendored RPM Fusion release
RPMs; only Videos requires the Free release RPM.

## Migrate an all-in-one RPM installation

Machines using the old `[atomic-desktop]` repository do not receive the split
as an ordinary update. Choose the apps first, close them, and then intentionally
replace your existing `atomic.repo` using the fresh-install commands above
(without running the example `dnf install`). The new configuration points to
`[atomic-rpms]`. If you configured the old repository in a separate file,
disable that entry too.

Upgrade the desktop and install the selected apps in **one DNF transaction**.
For example, preview the following transaction. Substitute the apps you want
to keep, then omit `--assumeno` to apply it after reviewing the changes:

```bash
sudo dnf --assumeno do --action=upgrade atomic-desktop \
    --action=install atomic-files atomic-terminal
```

The transaction replaces the legacy `atomic-fedora-dependencies` metapackage.
It leaves user data and configuration in place. After migration, sign out and
back in to start the new compositor and reopen your apps. There is no module
reload that can switch the running compositor to the new RPM release. Review
`dnf autoremove --assumeno` separately if you want to remove unused dependencies.

ATOMIC Manager can manage Fedora and ATOMIC RPM updates on other computers
over SSH. Managed computers do not need their own copy of Manager.

## Build and publish

Build the suite once and package its staged output (use an empty output
folder):

```bash
./scripts/build-suite.sh /path/to/stage
./packaging/build-rpm.sh /path/to/stage /path/to/rpms
```

An unsigned build is for local testing. The packages have the same source
revision and include update notes for every RPM.

### Publish one application

To update a single application without rebuilding and republishing the
whole suite, pass `--only` with its build target or package name (tested
for every application target; Files was the live pilot):

```bash
~/.local/bin/atomic-publish-rpm --only atomic-files
./packaging/publish-rpm.sh --only files
./scripts/build-suite.sh /path/to/stage files
./packaging/build-rpm.sh /path/to/stage /path/to/rpms --only atomic-files
```

Only that target is staged, built and signed, and only its RPM is uploaded
to a new release. Its repository entries are merged into the published
metadata, so every other package keeps pointing at its existing release
assets and no other machine is offered a spurious update. Machines see a
normal RPM update for just that application. Publish a full suite instead
when a change touches shared code (for example the Desktop Drive library
used by Files, Browser and Desktop), or publish each affected application
with `--only`. Test a Desktop-only install
and a selective migration from the monolithic RPM in disposable Fedora
containers before changing machines.

On the publishing machine, use `~/.local/bin/atomic-publish-rpm` from a clean `origin/main`
checkout. The helper signs with the local key via the login keyring. The RPMs
are GitHub Release assets; `gh-pages` hosts their signed metadata under
`atomic-rpms/`. The manual workflow `atomic-desktop.yml` calls the same
publisher. The old `atomic-desktop/` channel and its release assets are
retained so existing machines can opt in at their own pace.

`build-repo.sh` maintains the separate legacy/support repository at the Pages
root, including the old dependency metapackage and the vendored RPM Fusion
release packages. It does not publish app RPMs.
