# ATOMIC package repository

`atomic-fedora-dependencies` is a metapackage declaring every Fedora
package ATOMIC needs. Install it and `dnf autoremove` keeps those
packages; publish a newer version and `dnf upgrade` delivers dependency
changes.

The repository is a static `createrepo_c` tree served by GitHub Pages
from the `gh-pages` branch at <https://lamothe.github.io/atomic/>.

## Build

```bash
./packaging/build-repo.sh            # unsigned, into build/atomic-repo/
ATOMIC_REPO_GPG_KEY_ID=<keyid> ATOMIC_REPO_GPG_PASSPHRASE_FILE=<passphrase-file> ./packaging/build-repo.sh
```

## Publish (maintainer)

1. Build (signed) as above.
2. Update the `gh-pages` branch with the contents of `build/atomic-repo/`
   (including `repodata/` and, once created, `RPM-GPG-KEY-atomic`,
   `RPM-GPG-KEY-rpmfusion-*-fedora-*` and `atomic.repo`).
3. Enable GitHub Pages for the `gh-pages` branch in repository settings.

## Use on a machine

```bash
sudo cp packaging/atomic.repo /etc/yum.repos.d/atomic.repo
sudo dnf install -y atomic-fedora-dependencies
sudo dnf install -y atomic-desktop
```

RPM Fusion is guaranteed in two parts, neither of which assumes the
machine already has anything:

1. `rpmfusion-free-release` and `rpmfusion-nonfree-release` are hard
   requirements of both packages above, and the ATOMIC repository
   publishes vendored copies from [vendor](vendor/) (currently the
   45-4 builds from `download1.rpmfusion.org`, SHA-256 `6f7f61e7…ab75`
   and `cb9f9b90…c0f6`, verified 28 December 2026 with `rpm -K`
   against the RPM Fusion keys; `build-repo.sh` re-signs its copies
   with the ATOMIC key, payloads unchanged). dnf therefore resolves
   them in the same transaction on a fresh machine, with an older
   `atomic.repo`, or after RPM Fusion was removed. Installing them
   enables the RPM Fusion repositories. `atomic.repo` also enables
   those repositories directly, verified with the hosted RPM Fusion
   keys (`RPM-GPG-KEY-rpmfusion-*-fedora-$releasever` on the same
   GitHub Pages site); copying the current file is still the
   documented setup, but ATOMIC no longer depends on a machine
   already having it. When targeting a new Fedora release, host the
   matching key files and replace the vendored packages.

2. The RPM Fusion FFmpeg (with H.264) is guaranteed by
   `atomic-rpmfusion-ffmpeg.service`, shipped and enabled by
   `atomic-fedora-dependencies`. It cannot be a hard requirement: it
   only resolves once RPM Fusion is enabled, and it conflicts with
   Fedora's `ffmpeg-free`. The service runs after installation and at
   every boot; when `ffmpeg` already provides `libx264` it exits
   quietly, otherwise it performs the same swap `install.sh` does and
   retries on failure (`journalctl -u atomic-rpmfusion-ffmpeg`).
   Removing RPM Fusion or FFmpeg therefore self-heals at the next
   boot or ATOMIC update — no machine state is assumed. Mask the
   service (`systemctl mask atomic-rpmfusion-ffmpeg.service`) to opt
   out deliberately. Until the service succeeds, ATOMIC Videos may
   lack H.264 encoding.

`install.sh` still installs the same packages directly and marks them
`user` as a fallback for machines without the repository.

## atomic-desktop RPM

`atomic-desktop.spec` packages a staged suite tree from
`scripts/build-suite.sh` as the single signed ATOMIC RPM, installed
system-wide under `/usr/lib/atomic-suite/` (alongside Updater installs
for now), with per-application vault capability files under
`/usr/share/atomic/capabilities/` (see `vault-design.md`).

The RPM also ships the [ATOMIC Register boot splash](../Desktop/docs/boot-splash.md)
as an opt-in Plymouth theme for Fedora, including Fedora Server.

```bash
./scripts/build-suite.sh /path/to/stage            # full suite
ATOMIC_REPO_GPG_KEY_ID=<keyid> ATOMIC_REPO_GPG_PASSPHRASE_FILE=<passphrase-file> \
    ./packaging/build-rpm.sh /path/to/stage
```

The resulting RPM is added to the same repository directory as the
dependencies metapackage.

Measured 26 December 2026 on Mercury: the full staged suite payload
is 696 MB installed and the resulting RPM is 210 MB, well within
GitHub Pages' 1 GB site limit (the suite was 1.8 GB installed before
the Electron sharing, ONNX removal and framework-dependent .NET
pruning). Publishing can therefore use the same Pages repository.

## Publishing the suite RPM from Mercury (primary path)

```bash
./packaging/publish-rpm.sh   # build, sign, GitHub Release, Pages metadata
```

Local publishing uses GPG on Mercury. Unlock the signing key at the GPG
prompt when needed; no Google Drive mount or passphrase file is required.
Keep private signing-key backups offline and separate from the passphrase.

The GitHub Actions workflow (`atomic-desktop.yml`) is a manual-dispatch
fallback that produces the same outputs.

Both publishing paths include an `updateinfo` advisory in the signed ATOMIC
Desktop repository metadata. ATOMIC Updater and DNF use it to show recent
changes for the offered RPM. The advisory is generated from the source
revision embedded in that RPM’s version, not from the checkout’s current tip.
