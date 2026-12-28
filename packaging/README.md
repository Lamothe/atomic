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

Copying the current `atomic.repo` matters: as well as the ATOMIC
repositories it enables RPM Fusion Free and Nonfree, verified with the
hosted RPM Fusion keys (`RPM-GPG-KEY-rpmfusion-*-fedora-$releasever`
on the same GitHub Pages site, copied from the matching
`rpmfusion-*-release` packages). `atomic-fedora-dependencies` requires
`rpmfusion-free-release`, `rpmfusion-nonfree-release` and `ffmpeg`, and
`atomic-desktop` declares the same requirements, so one
`dnf install atomic-desktop` on a fresh system installs RPM Fusion
Free and Nonfree and the RPM Fusion FFmpeg (with H.264). That only
resolves in a single transaction because `atomic.repo` enables RPM
Fusion before dnf starts; without them (and without the vendored
fallbacks below) no enabled repository provides `rpmfusion-*-release`,
and Fedora's `ffmpeg-free` does not provide `ffmpeg`. A machine that
already has all three packages installed does not need a new
`atomic.repo` to upgrade, because the requirements are already
satisfied; a machine missing any of them does, so check rather than
assume (see below). When targeting a new Fedora
release, host the matching RPM Fusion key files alongside
`atomic.repo`, and replace the vendored packages below.

The ATOMIC repository also publishes vendored copies of
`rpmfusion-free-release` and `rpmfusion-nonfree-release` from
[vendor](vendor/) (currently the 45-4 builds from
`download1.rpmfusion.org`, SHA-256 `6f7f61e7…ab75` and `cb9f9b90…c0f6`
respectively, verified 28 December 2026 with `rpm -K` against the
hosted RPM Fusion keys; `build-repo.sh` re-signs the copies it
publishes with the ATOMIC key, payloads unchanged). This is a
fallback for machines whose `atomic.repo` predates the RPM Fusion
sections above, or from which RPM Fusion was removed: dnf can still
resolve the `*-release` packages from the ATOMIC repository. It does
not cover `ffmpeg`, which is only in RPM Fusion itself — a machine
without the RPM Fusion FFmpeg still needs the current `atomic.repo`
copied first, as above. Do not assume an existing machine is already
covered: check `rpm -q rpmfusion-free-release
rpmfusion-nonfree-release ffmpeg` and refresh its `atomic.repo` if
any are missing. If Fedora's `ffmpeg-free` is already installed (it is
not on a fresh Fedora Server), the RPM Fusion `ffmpeg` conflicts with
it, so add `--allowerasing` to the install command to swap it, as
`install.sh` does.

`install.sh` still installs the same packages directly and marks them
`user` as a fallback for machines without the repository.

## atomic-desktop RPM

`atomic-desktop.spec` packages a staged suite tree from
`scripts/build-suite.sh` as the single signed ATOMIC RPM, installed
system-wide under `/usr/lib/atomic-suite/` (alongside Updater installs
for now), with per-application vault capability files under
`/usr/share/atomic/capabilities/` (see `vault-design.md`).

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

The GitHub Actions workflow (`atomic-desktop.yml`) is a manual-dispatch
fallback that produces the same outputs.

Both publishing paths include an `updateinfo` advisory in the signed ATOMIC
Desktop repository metadata. ATOMIC Updater and DNF use it to show recent
changes for the offered RPM. The advisory is generated from the source
revision embedded in that RPM’s version, not from the checkout’s current tip.
