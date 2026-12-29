# ATOMIC login

The ATOMIC compositor draws the login form directly over the blurred wallpaper. Fedora's `greetd` service authenticates through its packaged PAM configuration and launches ATOMIC. The greeter opens in PIN mode. Tap the on-screen digits and **Sign in** on a touchscreen, or click them with a mouse or touchpad. A physical keyboard also works. Select **Use password** or press **F2** to switch. Press **Tab** or click the username to edit it.

The desktop publishes its current wallpaper to `/var/cache/atomic/login-wallpaper.jpg`. The dedicated greeter account reads that image and blurs it for the login screen. The installer’s wallpaper at `/etc/atomic/login-wallpaper.jpg` remains the fallback.

The login screen uses the connected monitor’s preferred mode and ATOMIC’s automatic scale. On a 3840×2160 panel, 2× scale gives the login controls the same proportions as on a 1920×1080 display.

Input handover events from the desktop and greeter are recorded in the system journal, including device grabs, release failures, and retries. Inspect the current boot with `journalctl -b -t atomic-input-handover` (administrator access may be needed). The log contains device names and paths, not keystrokes or passwords.

## Fedora setup

From the `Desktop/` directory, pass a local wallpaper to the installer.

```sh
./scripts/install-greeter.sh /path/to/wallpaper.jpg
```

The installer builds ATOMIC before asking for administrator authentication once. It registers the desktop and the login screen and keeps the current default login manager.

## Set a PIN

After installing ATOMIC, run this from your account in a terminal.

```sh
sudo atomic-login-pin
```

Enter the same 4–12 digit PIN twice. This enrolls your local account for greetd and keeps Fedora's existing password sign-in available. Run the same command again to change your PIN. Five failed PIN attempts pause PIN verification for five minutes. You can still use your account password during the wait. To unlock your Login keyring at PIN sign-in, set its password to the same PIN in [Passwords and Keys](login-and-pin.md#unlock-the-login-keyring-at-sign-in).

If your machine already has a customized greetd PAM configuration, keep using its existing PIN setup. The enrollment command preserves local PAM overrides.

For touch-only sign-in, enrol a PIN beforehand. The keypad does not enter account passwords. If the login screen asks for a username and you need to sign in using only the keypad, set `user = your-username` in `/etc/atomic/greeter.conf` ahead of time. ATOMIC preselects the account automatically when it finds only one eligible local user.

## Switch at the next boot

Save your work and make sure you can log in on a text console or through SSH. ATOMIC's graphical greeter takes exclusive control of the keyboard and display, so starting greetd while a desktop session is active interrupts that session.

```sh
sudo systemctl enable --force greetd.service
```

Reboot after the command succeeds. Logging out alone returns to the currently running display manager.

If greetd is configured to start `atomic-session` automatically and all detected display connectors are disconnected (for example, because a screen is powered off), the desktop waits for a display without ending the login session. Once the screen is turned on and detected, ATOMIC starts without a second login or reboot. The graphical greeter still falls back to a text login if it cannot start.

At the ATOMIC login screen, **Ctrl+Alt+Esc** switches to a text login through the same service. If the graphical greeter cannot start, the wrapper also opens the text login. If the machine needs to return to GDM, run the following from a text console or SSH and then reboot.

```sh
sudo systemctl enable --force gdm.service
```

## Render a preview

Use the compositor's preview mode to render the same screen from your current session. The output path must be a new file.

```sh
dotnet run --project src/Atomic.Compositor -- \
    --greeter-preview /tmp/atomic-login.png /path/to/wallpaper.jpg
```
