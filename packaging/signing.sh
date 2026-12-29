# Shared signing helpers for ATOMIC packaging scripts. Source, don't exec.
# Requires: ATOMIC_REPO_GPG_KEY_ID, optionally ATOMIC_REPO_GPG_PASSPHRASE_FILE.

atomic_preset_passphrase() {
    [[ -n "${ATOMIC_REPO_GPG_PASSPHRASE_FILE:-}" ]] || return 0
    local keygrip preset candidate
    keygrip="$(gpg --batch --with-colons --with-keygrip --list-secret-keys "$ATOMIC_REPO_GPG_KEY_ID" | awk -F: '$1 == "grp" {print $10; exit}')"
    preset=""
    for candidate in "$(command -v gpg-preset-passphrase || true)" \
        /usr/bin/gpg-preset-passphrase \
        /usr/libexec/gpg-preset-passphrase \
        /usr/lib/gnupg/gpg-preset-passphrase; do
        if [[ -x "$candidate" ]]; then
            preset="$candidate"
            break
        fi
    done
    [[ -n "$preset" ]] || { printf 'gpg-preset-passphrase not found on this system\n' >&2; return 1; }
    "$preset" --preset "$keygrip" < "$ATOMIC_REPO_GPG_PASSPHRASE_FILE"
}

atomic_sign_rpms() {
    [[ -n "${ATOMIC_REPO_GPG_KEY_ID:-}" ]] || { printf 'WARNING: packages are unsigned. Set ATOMIC_REPO_GPG_KEY_ID to sign them.\n' >&2; return 0; }
    printf 'Signing packages with key %s\n' "$ATOMIC_REPO_GPG_KEY_ID"
    atomic_preset_passphrase
    rpmsign --addsign --key-id "$ATOMIC_REPO_GPG_KEY_ID" "$@"
}

atomic_resign_rpms() {
    # Replace all existing signatures with ours. Needed for vendored
    # third-party packages (packaging/vendor/): rpmsign --addsign
    # refuses packages that already carry a legacy signature, while
    # --resign re-signs them cleanly. Payloads are unchanged.
    [[ -n "${ATOMIC_REPO_GPG_KEY_ID:-}" ]] || { printf 'WARNING: packages are unsigned. Set ATOMIC_REPO_GPG_KEY_ID to sign them.\n' >&2; return 0; }
    printf 'Re-signing packages with key %s\n' "$ATOMIC_REPO_GPG_KEY_ID"
    atomic_preset_passphrase
    rpmsign --resign --key-id "$ATOMIC_REPO_GPG_KEY_ID" "$@"
}

atomic_sign_metadata() {
    [[ -n "${ATOMIC_REPO_GPG_KEY_ID:-}" ]] || return 0
    local signing_args=(--local-user "$ATOMIC_REPO_GPG_KEY_ID")
    if [[ -n "${ATOMIC_REPO_GPG_PASSPHRASE_FILE:-}" ]]; then
        signing_args+=(--batch --pinentry-mode loopback --passphrase-file "$ATOMIC_REPO_GPG_PASSPHRASE_FILE")
    fi
    printf 'Signing repository metadata\n'
    gpg --yes --detach-sign --armor "${signing_args[@]}" --output "$1" "$2"
}
