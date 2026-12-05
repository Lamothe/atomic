# ATOMIC login

The ATOMIC compositor draws the login form directly over the blurred wallpaper. Fedora's `greetd` service authenticates through its packaged PAM configuration and launches ATOMIC. Press Enter to sign in or Tab to edit the username.

The desktop publishes its current wallpaper to `/var/cache/atomic/login-wallpaper.jpg`. The dedicated greeter account reads that image and blurs it for the login screen. The installer’s wallpaper at `/etc/atomic/login-wallpaper.jpg` remains the fallback.

The login screen uses the connected monitor’s preferred mode and ATOMIC’s automatic scale. On a 3840×2160 panel, 2× scale gives the login controls the same proportions as on a 1920×1080 display.

Input handover events from the desktop and greeter are recorded in the system journal, including device grabs, release failures, and retries. Inspect the current boot with `journalctl -b -t atomic-input-handover` (administrator access may be needed). The log contains device names and paths, not keystrokes or passwords.

## Fedora setup

From the `Desktop/` directory, pass a local wallpaper to the installer.

```sh
./scripts/install-greeter.sh /path/to/wallpaper.jpg
```

The installer builds ATOMIC before asking for administrator authentication once. It registers the desktop and the login screen and keeps the current default login manager. Fedora's packaged PAM configuration accepts your account password. Machines already configured for PIN login through greetd can keep using their existing PAM configuration.

## Switch at the next boot

Save your work and make sure you can log in on a text console or through SSH. ATOMIC's graphical greeter takes exclusive control of the keyboard and display, so starting greetd while a desktop session is active interrupts that session.

```sh
sudo systemctl enable --force greetd.service
```

Reboot after the command succeeds. Logging out alone returns to the currently running display manager.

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
