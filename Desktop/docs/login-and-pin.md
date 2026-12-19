# ATOMIC PIN and keyring

ATOMIC opens in PIN mode with an on-screen keypad. Select **Use password**
or press **F2** for account password sign-in.

On a new install, enroll your local account from a terminal:

```sh
sudo atomic-login-pin
```

If greetd already has a local configuration for your PIN, use
`sudo atomic-pin --set` to change the PIN in that configuration.
The helper prompts twice and stores its verifier in `/etc/atomic/pin`, readable
only by root. To check whether a PIN is set, run `sudo atomic-pin --check`.

## Unlock the Login keyring at sign-in

Open **Passwords and Keys**, right-click the **Login** keyring, and choose
**Change Password**. Enter its current password, then set the new password to
the same PIN. The keyring now has the protection of that PIN. Pick a long PIN
and update both settings when it changes. If you sign in with your account
password, unlock the keyring separately when prompted.
