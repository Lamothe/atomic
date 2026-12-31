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

- ATOMIC Desktop, its apps and the shared Electron runtime are signed
  and published as separate RPMs in one release (see `README.md`).
- Each app RPM owns its capability file in
  `/usr/share/atomic/capabilities/`, declaring what the app may read.
  The broker checks ownership of the native executable or of both the
  shared Electron executable and the packaged app it loads.
  Package signature plus rpmdb file hashes cover it; no separate
  manifest artefact is needed.
- Vault access still requires a connection to the ATOMIC Desktop broker.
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
3. Ship per-application capability files in their respective signed
   RPMs, with the desktop and app packages published together.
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
verified. This legacy Desktop vault is separate from the Browser vault and
is no longer accessed by Browser.

Browser has its own encrypted login file in **My Drive → ATOMIC Browser
Sync** and unlocks it locally using the passphrase saved in its system keyring
entry. Desktop Drive transfers the encrypted file without receiving the key
or plaintext. The Browser vault is not a backup of Desktop secrets. The RPM
signing passphrase stays in Mercury’s local system keyring.
