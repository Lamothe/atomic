# ATOMIC PIN and keyring

ATOMIC's greeter sends the sign-in secret to Fedora's greetd PAM service. The
packaged PAM stack enables account password sign-in. PIN sign-in requires a
local PAM override for the intended account that calls ATOMIC's PIN verifier,
retains Fedora's password authentication and lockout policy, and preserves the
GNOME Keyring auth and session hooks.

On a machine configured for PIN sign-in, set or change the PIN from a terminal:

```sh
sudo atomic-pin --set
sudo atomic-pin --check
```

The helper prompts twice and stores its verifier in `/etc/atomic/pin`, readable
only by root. Enter the PIN in the greeter's password field.

## Unlock the Login keyring at sign-in

Open **Passwords and Keys**, right-click the **Login** keyring, and choose
**Change Password**. Enter its current password, then set the new password to
the same PIN. The keyring now has the protection of that PIN. Pick a long PIN
and update both settings when it changes. If you sign in with your account
password, unlock the keyring separately when prompted.
