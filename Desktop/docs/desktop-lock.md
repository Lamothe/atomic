# ATOMIC desktop lock

**Super+L** locks the running ATOMIC session. The unlock screen uses the ATOMIC
login screen's layout, wallpaper and keypad. It always authenticates the account
that owns the session; you can't switch users from the unlock screen. Use the
Fedora account password by default. Apps stay open and background work can
continue while the desktop is locked.

The compositor displays the unlock screen on all its outputs instead of client
windows and consumes input before it reaches the desktop. Its screenshot and
synthetic-input controls are unavailable while locked. This is a local screen
lock, not isolation from processes already running as the desktop user or
protection against someone with access to the underlying disk.

## Boot into a locked session

This is an **opt-in, per-machine** setting. For systemd startup without a greeter, follow [supervised desktop](supervised-desktop.md) instead of the greetd steps below. Install the current Desktop RPM and
first verify that **Super+L** locks and your account password unlocks the live
session. Keep a way back in through SSH or a local administrator console.

In the machine's active greetd TOML configuration, keep the existing
`[default_session]` section as the fallback after sign-out. Set the first
session on boot to the following, choosing the intended local account:

```toml
[initial_session]
command = "/usr/bin/atomic-session --start-locked"
user = "michael"
```

Ordinary logins and kiosk auto-login entries without `--start-locked` are
unchanged. This setting does not enable automatic login or locking on other
machines. Keep the existing interactive greeter for recovery.

## Optional PIN reauthentication

The password is verified by Fedora PAM (`atomic-lock`). A machine already
using ATOMIC's enrolled PIN can also grant the session user access to the
**existing rate-limited PIN verifier**, without granting access to the PIN
file or arbitrary root commands. For an RPM installation, an administrator can
add this exact command to the local sudoers policy using `visudo`:

```sudoers
michael ALL=(root) NOPASSWD: NOLOG_INPUT: /usr/lib/atomic-suite/current/pin/atomic-pin --greetd
```

Restrict it to the enrolled account and this exact command. The lock passes the
PIN by a private pipe. Press **F2** to switch between password and PIN. To
present the keypad by default at boot, add `--lock-pin` after `--start-locked`.

Desktop authentication and the Secret Service keyring are separate. This lock
screen does **not** unlock an already-locked keyring; use the keyring's own
unlock prompt or a normal authenticated greetd login. No keyring password is
stored or changed by the desktop locker.
