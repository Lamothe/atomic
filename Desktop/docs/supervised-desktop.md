# Run ATOMIC Desktop under systemd

Use this boot path for a single-owner, single-seat ATOMIC machine. A system
service owns tty1 and runs the compositor as the designated user, never as
root. PAM registers that console session with logind for device access; it
doesn't collect a password or unlock the keyring. No greeter is needed on this
boot path. Installing the Desktop RPM doesn't select it automatically.

The unit restarts the desktop after an ordinary exit or a crash. Repeated
failures are limited to five starts in a minute. The dashboard's **Reload
Desktop** action exits cleanly; systemd starts the newest installed release.
Save work first. Wayland clients may exit or lose their display connection.
After unlocking, ATOMIC opens the Dashboard if there are no visible windows.
The desktop is black when no wallpaper is available.
Use systemd's journal to distinguish a reload from a crash:

```sh
journalctl -b -u atomic-desktop@michael.service
```

## Select the owner and boot policy

Install the Desktop RPM first. Keep SSH or a separate recovery console
available. The owner needs membership of `input`, as for the greeter path.
Set the protected-machine override with `sudo systemctl edit
atomic-desktop@michael.service`, substituting the chosen account in the unit
name. Omit this override on an unlocked kiosk:

```ini
[Service]
ExecStart=
ExecStart=/usr/bin/atomic-session --start-locked
```

Keep `--start-locked` on every launch, including after a crash. Add `--lock-pin`
only after setting up the per-account PIN authorisation in [Desktop lock](desktop-lock.md).
The PIN unlocks the desktop; keyring unlocking is still separate.

To select the new boot path, enable the instance and disable the existing
TTY1 greeter for the *next boot*, without `--now`. For greetd:

```sh
sudo systemctl enable atomic-desktop@michael.service
sudo systemctl disable greetd.service getty@tty1.service
```

If `kmsconvt@tty1.service` is enabled, mask that **instance** before rebooting
(`sudo systemctl mask kmsconvt@tty1.service`, without `--now`). Fedora's KMS
console can start in place of `getty@tty1` and retain the graphics device;
disabling the text getty alone does not prevent that. Keep an ordinary recovery
console on a different VT.

On the pilot, verify cold boot, unlock, **Reload Desktop**, then unlock again.
After saving work, test a compositor failure. Check that the service restarts
and, on protected machines, shows the unlock screen again before any desktop
content. Do not switch other machines until these checks pass.

## Recover

From SSH, disable the instance and re-enable the original display manager for
the next reboot. On a greetd system:

```sh
sudo systemctl disable atomic-desktop@michael.service
sudo systemctl enable greetd.service getty@tty1.service
```

If you masked `kmsconvt@tty1.service` for the trial, remove that mask with
`sudo systemctl unmask kmsconvt@tty1.service` to restore its original policy.

Use `sudo systemctl reset-failed atomic-desktop@michael.service` to clear the
restart limit once the underlying failure has been fixed.
