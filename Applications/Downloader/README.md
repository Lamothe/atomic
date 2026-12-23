# ATOMIC Downloader

ATOMIC Downloader is the ATOMIC desktop BitTorrent client. Its Electron and Vue interface uses an iris accent, with a local C# backend powered by MonoTorrent.

## Run

Install Node.js, npm and the .NET 10 SDK, then from this directory run:

```sh
npm ci
npm start
```

If Electron's binary was not installed by `npm ci`, run `npm run setup:electron` first. The application builds the interface and backend before launching. Settings and transfer state are stored in Electron's user data directory; downloads default to `~/Downloads/ATOMIC Downloader` and can be changed in settings.

If you are upgrading from an older installation, close ATOMIC Downloader before opening the updated app. It migrates your saved transfers and settings without moving any downloaded files.

Use **Quit** in the taskbar context menu to exit Downloader and save transfer state.

Add `.torrent` files with the toolbar or drag and drop, or paste magnet links. Select a transfer for its files, trackers, limits and controls. Removing a transfer keeps downloaded files unless the delete option is explicitly selected.

## Verification

```sh
npm run build
npm test
dotnet test backend/Atomic.Downloader.Tests/Atomic.Downloader.Tests.csproj
```

The backend tests use local sockets and may need to run outside a network-restricted sandbox.
