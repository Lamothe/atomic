# ATOMIC Videos

ATOMIC Videos is the standalone desktop version of Atomic's Videos app. Browse movie posters and TV series, pick an episode by season, and resume playback where you left off. The app runs on Electron with a local .NET 10 backend that starts and stops with the window.

One window hosts every source: the **Local** library, **Netflix**, **Crunchyroll**, **Jellyfin**, and **YouTube**. Use the source tabs at the top to switch. The streaming tabs are embedded views restricted to each service's own sites and sign-in pages, each with its own sign-in session.

## Open a video file

In ATOMIC Files, right-click a video and choose **Open With… → Videos**. Use
**Set as Default** if you want double-clicking files of that type to open them
in Videos. Installing the suite doesn't change your existing default player.

Files don't need to be in the Videos library: Videos plays local files and
files on mounted storage without importing them. Playback starts fullscreen
with no source tabs. Press **Esc** for windowed playback or use **Back to
library** to return to the source tabs. Opening another file uses the same
window, even if a streaming tab is showing. The source launcher also
accepts `./launch-atomic --open-file '/path/to/video.mp4'`.

## Run from source

Install Node.js 24, the .NET 10 SDK, and FFmpeg with FFprobe. In this folder, run:

```sh
npm ci
npm run setup:electron
npm start
```

After the first build, run `npm exec -- electron .` to open the app without rebuilding. Press **Ctrl+R** (**Cmd+R** on macOS) or **F5** to reload the active source.

`npm start` uses the stock Electron runtime, which has no Widevine component: local playback works, but Netflix and Crunchyroll protected video cannot play and the source bar says so. For protected playback, build first (`npm run build`), then use the pinned Castlabs runtime:

```sh
./setup-runtime   # downloads and checks the pinned runtime in the shared cache
./launch-atomic   # ATOMIC Videos on the Castlabs (Widevine-capable) runtime
```

Add `--streaming=netflix`, `--streaming=crunchyroll`, `--streaming=jellyfin` or `--streaming=youtube` to open straight on a service. The suite installer stages Videos with this runtime already in place, so the installed ATOMIC Videos needs no extra step.

Streaming notes:

- Sign-in is per service (separate session partitions) and never touches ATOMIC Browser. On first use, an existing sign-in from the retired ATOMIC Netflix app is copied into Videos automatically; Crunchyroll and Jellyfin need a fresh sign-in.
- Top-level navigation is HTTPS-only and stays on each service's own pages, except for the Google Accounts sign-in page in the YouTube tab. Pop-ups and downloads are disabled. Subresources such as video CDNs are allowed. Fullscreen is allowed from the service pages.
- Jellyfin is Michael's own server on platinum, reached over HTTPS on the LAN at `https://videos.atomic.lan` (Atomic.Gateway on platinum, with a certificate from the local CA trusted by this machine). It serves no DRM, so the tab needs no Widevine runtime (and shows no Widevine notice); its HTTPS origin is a secure context for the web client's transcoded playback, and top-level navigation cannot leave it.
- YouTube loads the regular desktop site. Public videos don't need sign-in or Widevine. The tab can open `https://accounts.google.com` for sign-in, but Google may reject sign-in from an embedded browser.
- **Alt+Home** returns to the service home, **Alt+Left** / **Alt+Right** navigate, and the source bar has back, forward, reload and home buttons. **Ctrl+R** / **F5** reload the active source.
- Playback still needs normal sign-in and a licence from the service itself; Widevine being present does not guarantee a service accepts the player.

The Castlabs build is a prerelease Electron (the older stable Castlabs build crashed at sandbox startup on Fedora 45). Keeping streaming inside Videos means Videos now runs on it in the suite build, while the other suite apps keep the shared stock runtime. Do not browse the web generally in the streaming views — they only navigate within the supported services and their sign-in pages.

## Library and watch history

ATOMIC Videos reads `~/Videos/Movies` and `~/Videos/Series` by default. It uses the same filenames, season folders, and `.tmdb` artwork cache as Atomic. To use a different library or enable new artwork downloads, create a `settings.local.json` file in the project directory:

```json
{
  "Video": {
    "VideoRoot": "/path/to/Videos",
    "TmdbApiKey": "your-key"
  }
}
```

ATOMIC Videos stores watched flags and resume points in its Electron profile. On first launch with a `history.local.json` file in the project directory, it imports the Atomic `video-watched:` and `video-progress:` entries without overwriting any entries already in the desktop profile. That file is a JSON object whose keys and string values come from Atomic's browser storage. Both local JSON files are gitignored.
