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

## Troubleshoot a black gap before the logo returns

On Fedora with the RPM Fusion NVIDIA driver, Plymouth can start on the firmware framebuffer (`simpledrm`) and lose it when `nvidia_drm` takes over. If Plymouth is still running at that point, it can redraw the held ATOMIC mark on the new display. This can look like a second splash. Check the timing on the affected boot:

```bash
journalctl -b -o short-monotonic --no-pager | grep -Ei 'simpledrm|nvidia-drmdrmfb|plymouth-(start|quit)|Started greetd'
```

If the NVIDIA framebuffer appears between Plymouth starting and quitting, you can test loading NVIDIA before Plymouth. The RPM Fusion package normally leaves NVIDIA out of the boot image so driver updates don't need to rebuild it. Keep an older kernel entry available, check that the NVIDIA module is installed for the running kernel, and rebuild only that kernel's boot image:

```bash
modinfo -k "$(uname -r)" -F filename nvidia_drm &&
    sudo dracut --force --force-drivers 'nvidia nvidia_modeset nvidia_drm' --kver "$(uname -r)"
```

Reboot into that kernel and check the log again: `nvidia-drmdrmfb` should now appear before Plymouth starts. A brief blank when the login screen takes control can still occur; this test targets the earlier framebuffer switch. This is a one-off test, not a persistent dracut setting. If you update your NVIDIA driver, rebuild the test image or roll it back before rebooting, so the boot image doesn't load stale modules. To restore RPM Fusion's normal late loading, rebuild again without `--force-drivers`:

```bash
sudo dracut --force --kver "$(uname -r)"
```

If the test kernel won't boot, select the older entry in GRUB, then run the rollback command with the affected kernel's full release in place of `$(uname -r)`.

## Switch back

Remove `/etc/dracut.conf.d/55-atomic-register.conf`, then select the previous theme with `sudo plymouth-set-default-theme PREVIOUS_THEME --rebuild-initrd`. If you were using Fedora's default theme, use `sudo plymouth-set-default-theme --reset --rebuild-initrd` instead. Switch back before removing the RPM.

If the splash gets in the way of troubleshooting, press **Esc** to see boot messages or add `plymouth.enable=0` to the GRUB entry for one boot. Firmware and GRUB output, and messages after Plymouth hands the display back, are outside the theme's control.
