# ATOMIC boot splash

The `atomic-desktop` RPM includes **ATOMIC Register** as a Plymouth theme. Its reveal plays once during startup, then holds the ATOMIC mark. Restart and power-off use the still mark. Plymouth can interrupt the artwork for prompts and does not delay boot to finish playing it.

Installing or upgrading the RPM does not change the selected theme, rebuild a boot image or change GRUB. Register also works on Fedora Server; the RPM pulls in the graphical Plymouth renderer and prompt support.

## Enable Register

Boot the kernel you normally use before running these commands. Take note of the existing theme so you can switch back:

```bash
plymouth-set-default-theme
sudo install -Dm644 /usr/share/atomic/boot-splash/55-atomic-register.conf /etc/dracut.conf.d/55-atomic-register.conf
sudo plymouth-set-default-theme atomic-register --rebuild-initrd
```

The snippet provides the font helper in the initramfs so Plymouth can render text early in boot. The last command selects Register and rebuilds the boot image for the **running kernel**. Reboot after it succeeds. Keep the normal Fedora `rhgb quiet` options; there is no need to suppress system errors or change GRUB. On a multi-boot machine, check the selected boot entry still points to the kernel you configured.

## Refresh the splash after an update

An RPM update replaces the theme files on disk but does not rebuild the boot image, so the splash keeps playing the artwork embedded in the current initramfs. If an update changes the artwork and Register is still the selected theme, boot the kernel you normally use, rebuild the boot image and reboot:

```bash
sudo plymouth-set-default-theme atomic-register --rebuild-initrd
```

## Switch back

Remove `/etc/dracut.conf.d/55-atomic-register.conf`, then select the previous theme with `sudo plymouth-set-default-theme PREVIOUS_THEME --rebuild-initrd`. If you were using Fedora's default theme, use `sudo plymouth-set-default-theme --reset --rebuild-initrd` instead. Switch back before removing the RPM.

If the splash gets in the way of troubleshooting, press **Esc** to see boot messages or add `plymouth.enable=0` to the GRUB entry for one boot. Firmware and GRUB output, and messages after Plymouth hands the display back, are outside the theme's control.
