# ATOMIC Vault and application trust design

Agreed direction, 26 December 2026. The design below records the original
plan; see [Current storage](#current-storage) for the shipped paths.

## Goals

- One encrypted vault, synced through Google Drive, holding both
  ATOMIC Browser logins and general secrets (for example the RPM
  signing passphrase for local builds).
- ATOMIC Desktop is the gatekeeper. Only ATOMIC applications may
  request vault access, and only via ATOMIC Desktop.
- Development and agent assistance must never require access to the
  production vault or its passphrase.

## Distribution and trust

- The ATOMIC suite is moving to a single signed RPM
  (`atomic-desktop`, name TBC), built and signed with the ATOMIC
  package signing key and published through the ATOMIC package
  repository (see `README.md` in this directory).
- A capabilities file per application ships inside the signed RPM
  (path TBC), declaring which vault entries that application may read.
  Package signature plus rpmdb file hashes cover it; no separate
  manifest artefact is needed.
- ATOMIC applications are only ever launched by ATOMIC Desktop.
  Before launching an application Desktop:
  1. resolves the binary's owning package in rpmdb and checks it is
     the signed ATOMIC package;
  2. hashes the binary and compares it with the rpmdb file digest;
  3. records `pid -> app ID -> capabilities` for the session.
  Vault requests are then checked against that in-memory registry.
  The hash is paid once per launch, not once per vault request.
- Unsigned development builds are trusted only by explicit,
  per-binary user approval in Desktop (hash shown), never silently.
- fs-verity/IMA measurement is a possible later hardening step; it is
  not required for the first implementation.

## Vault

- One encrypted vault file in the user's Google Drive `ATOMIC` folder
  (existing `atomic-vault.encrypted`), schema v2: typed entries
  (`login` for Browser records, `secret` for general encrypted
  values), each tagged with the application IDs allowed to read it.
  Existing v1 Browser logins migrate unchanged.
- A random master key encrypts the file, wrapped by a key derived
  from the vault passphrase (existing 600k-iteration KDF parameters).
- ATOMIC Desktop unlocks the vault at login and holds the master key
  in its own memory only. Applications never receive the master key.
- Sync merges entries by `updated` timestamp, as the current Browser
  vault does.

## Access model

- Applications request entries through ATOMIC Desktop, which checks
  the session registry (launched PID, verified hash, app ID) and the
  entry's capability tag before releasing a value.
- Sensitive entries may require fresh user consent at the Desktop;
  grants are remembered per application and entry, and are auditable.
- This is a trusted-suite boundary, not a defence against code
  already running as the user outside ATOMIC applications.

## Agents, development, and recovery

- Production vault passphrase and master key are never given to
  agents, embedded in code, or stored in CI. The RPM signing key in
  GitHub Actions secrets is a separate deployment copy for CI builds.
- Development uses throwaway test vaults with test passphrases.
- When a task genuinely needs a production secret (for example
  local signing), the request is presented at the Desktop and the
  user approves a time-limited grant for that entry.
- Recovery is through the user's vault passphrase in the Browser UI;
  losing the signing key means rotating to a new key and republishing
  the repository, not losing data.

## Implementation steps

1. This design.
2. Generalise `Atomic.Vault` to typed, capability-tagged entries
   (schema v2) with migration and tests. Done 26 December 2026:
   format v2 envelopes, v1 files migrate on read, the legacy login
   sync is preserved for Browser, and `vault-sync` exposes entries.
3. Ship per-application capability files and move suite packaging to
   the single signed RPM. Started 26 December 2026: `atomic-desktop.spec`
   and `build-rpm.sh` package a staged suite tree (tested end-to-end
   signing on a Terminal-only stage), capability files ship inside the
   RPM, and the RPM coexists with Updater installs under
   `/usr/lib/atomic-suite/`. CI builds the full suite in a Fedora
   container, signs the RPM (210 MB, 696 MB payload) and publishes it
   as a GitHub Release asset (GitHub's 100 MB git file limit rules out
   committing it to gh-pages), with signed metadata on Pages using a
   createrepo location prefix pointing at the release asset. Primary publishing is local via `publish-rpm.sh` on Mercury
   (CI workflow retained as manual fallback). Remaining:
   install and prove the RPM on a machine (log out/in), then flip
   machines from Updater-built installs to the RPM.
4. Add the Desktop broker protocol and session registry (hash at
   launch, PID tracking).
5. Integrate Browser logins, then move local secret use (for example
   the RPM signing passphrase) into vault `secret` entries.

## Current storage

The login-unlocked Desktop broker opens `atomic-vault.encrypted` from
`${XDG_DATA_HOME:-$HOME/.local/share}/atomic/vault`. It no longer discovers a
vault under the Google Drive mount. `ATOMIC_VAULT_DIR` can still specify a
local directory. If the broker was previously using a mounted vault, copy the
existing encrypted file to the local directory (owner-only permissions),
without overwriting a different local vault, then sign out and back in to
unlock it as before. Keep the old encrypted file until the new location is
verified. Optional Browser password sharing is configured in Desktop’s
Google Drive interface. It uses a separate encrypted login file in the
Browser sync folder and is not a backup of general Desktop vault secrets. The RPM signing passphrase stays in Mercury’s local
system keyring.
