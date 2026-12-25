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
