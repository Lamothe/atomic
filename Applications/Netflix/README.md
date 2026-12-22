# ATOMIC Netflix

An independent, experimental desktop viewer for the Netflix website. It uses Castlabs Electron for Content Security 46.0.0-alpha.15 on Linux x86-64, with a separate profile. It does not replace or share sign-in data with ATOMIC Browser. Netflix playback in this viewer needs normal sign-in and a playback licence from Netflix.

## Install with the suite

Select **ATOMIC Netflix** from the application menu after installing the suite. To stage just the viewer, run `scripts/build-suite.sh /path/to/stage netflix` from the suite root. The build stages its own Electron runtime; the viewer keeps its sign-in and Widevine data in its own profile.

## Run from source

```sh
./setup-runtime
./launch-atomic
```

Source setup requires `curl`, `unzip` and `sha256sum`. It downloads and checks the pinned Castlabs runtime in `${XDG_CACHE_HOME:-$HOME/.cache}/atomic/browser-widevine` (shared with the ATOMIC Browser Widevine experiment; only the runtime files are shared). The viewer downloads and updates Google’s Widevine module when you run it. Widevine is not bundled.

Top-level navigation stays on HTTPS Netflix pages; pop-ups and downloads are disabled. Normal subresources, including video from Netflix’s CDNs, are allowed. **Alt+Home** returns to Netflix, **Alt+Left** goes back, and **Ctrl+R** reloads. Press **Alt** to expose the menu.

Keeping the runtime in a Netflix-only viewer limits where it browses; it does not replace runtime security updates. The older stable Castlabs 45.5.0 build was tested but crashed at sandbox startup on Fedora 45, even in a minimal app. The viewer uses the same prerelease that worked in the ATOMIC Browser Widevine experiment instead. The standard ATOMIC Browser still uses its own Electron runtime.

Run `node --test` to check the navigation policy.
