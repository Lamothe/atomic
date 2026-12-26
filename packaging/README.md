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
   (including `repodata/` and, once created, `RPM-GPG-KEY-atomic`).
3. Enable GitHub Pages for the `gh-pages` branch in repository settings.

## Use on a machine

```bash
sudo cp packaging/atomic.repo /etc/yum.repos.d/atomic.repo
sudo dnf install -y atomic-fedora-dependencies
```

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

Note on publishing: the full suite payload is about 1.8 GB before
compression, which exceeds GitHub Pages' 1 GB site limit. Publishing
the suite RPM needs a different host for the payload (for example
GitHub Releases) or for the whole repository; the dependencies
repository stays on Pages. Decide before publishing a full suite RPM.
