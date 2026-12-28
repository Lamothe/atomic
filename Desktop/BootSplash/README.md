# ATOMIC Register theme assets

`atomic-register/` is the Plymouth theme as installed by the RPM. `frame-0.png` through `frame-34.png` are the one-shot reveal, sampled at 20 frames per second and cropped around a common centre on black. `hold.png` uses the same centre with a tighter crop. Keep the area below the mark clear so the theme can display disk-unlock prompts and other messages.

`55-atomic-register.conf` is the opt-in dracut snippet, installed as a template outside the system configuration directories. See [ATOMIC boot splash](../docs/boot-splash.md) for activation and recovery instructions.
