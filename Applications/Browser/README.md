# ATOMIC Browser

ATOMIC is a desktop Chromium browser with a .NET 10 host, an Electron interface, built-in ad and tracker blocking, a password vault, site customisations, and a local MCP server.

## Run the desktop app

Use Node.js 24 or later and the .NET 10 SDK. On Linux, use a graphical session and unlock your system keyring to import or fill passwords.

```sh
npm ci
npm run setup
npm start
```

`npm run setup` installs the pinned Electron runtime. From this directory, run `./launch-atomic` on Linux or `npm start` to build and launch through .NET.

Open **ATOMIC Browser** from the application menu after installing the suite or the prepared workspace launcher. On Fedora, the suite registers ATOMIC Browser for HTTP and HTTPS links. The ATOMIC session reapplies this default at login; there is no browser selector in ATOMIC settings.

## Browse and adjust protection

Searches from the start page and address bar use DuckDuckGo. ATOMIC ships with EasyList and EasyPrivacy and uses filter-list exceptions to preserve site features where possible. The shield reports blocked requests and can pause protection for the current registrable domain, including its subdomains. **Settings → Privacy** provides an ads-only mode, paused sites, and a manual filter update. Filter updates contact EasyList when selected.

Requests for notifications, location, or camera and microphone access are denied immediately unless you’ve already allowed them. The browser shows a notice below the address bar without interrupting the page. Choose **Not now** to dismiss it for the current page, **Don’t ask again** to save a block for that site and permission, or **Allow for this session** and then retry on the site or reload the page. To remove a saved block, open **Settings → Privacy → Blocked site permissions** and select **Ask again**.

Links opened in background tabs start loading when you first select the tab, so media cannot autoplay in an unseen tab.

On Linux, clicking a magnet link opens ATOMIC Downloader directly if it is installed. The link is shown for review before starting a transfer.

Press **Ctrl+Shift+T** (**Command+Shift+T** on macOS) to reopen the last closed tab with its Back and Forward history. Repeat the shortcut to reopen earlier tabs from this browser session.

Press **Ctrl+F** (**Command+F** on macOS) to find text on the current page. Use **Enter** for the next match, **Shift+Enter** for the previous match, and **Esc** to close the search bar.

ATOMIC keeps regular browsing data in a local Chromium profile. Its app code includes no usage analytics or account sign-in. Websites and services you visit can still receive your browsing requests. The first release uses an explicitly installed Electron version, with security updates applied by updating the application dependencies.

Use the page zoom control or **Ctrl +**, **Ctrl −**, and **Ctrl 0** to zoom in, out, or reset. Use **Command** on macOS. ATOMIC remembers the zoom for each site. Guardian crosswords, Connections, and Strands open in dark mode. Use the moon button to switch between dark mode and the site's appearance. ATOMIC remembers each site's choice.

## Spelling

Browser checks spelling in regular web-page text fields using the system’s preferred supported language. Right-click an underlined word to choose a correction or add it to your dictionary. Spellcheck is off in the address bar, Home search box and AI browsing tabs. On Linux and Windows, Electron downloads the language dictionary when needed; it checks what you type locally.

## Protected playback

ATOMIC Browser’s standard Electron runtime does not include Widevine. Netflix and other services that require it cannot play protected video in this build. Netflix may display `M7701-1003` and suggest changing Chrome’s protected-content settings, but those settings do not apply to ATOMIC.

With the streaming page open, choose **Settings → Playback → Open this page in your default browser** if your default browser supports the service. Otherwise, copy the address into a supported browser such as Google Chrome. Only the page address is passed; sign-in and site data stay in each browser. See [Netflix’s supported browsers and system requirements](https://help.netflix.com/en/node/30081).

### Experimental Widevine build (Linux x86-64)

This is a separate test build, not a replacement for the pinned Electron runtime. It uses Castlabs’ prerelease runtime and an isolated profile, `ATOMIC Browser (Widevine test)`, under your configuration directory. Do not use the prerelease for everyday browsing. Keep the stock build installed.

Install the [Castlabs test release](https://github.com/castlabs/electron-releases/releases/tag/v46.0.0-alpha.15%2Bwvcus) runtime in the cache directory expected by the launcher. For a fresh install:

```sh
cache="${XDG_CACHE_HOME:-$HOME/.cache}/atomic/browser-widevine"
mkdir -p "$cache"
curl -fL 'https://github.com/castlabs/electron-releases/releases/download/v46.0.0-alpha.15%2Bwvcus/electron-v46.0.0-alpha.15%2Bwvcus-linux-x64.zip' -o "$cache/ecs.zip"
(cd "$cache" && printf '%s  ecs.zip\n' 03e6dbcc2108914e3ab963494f9b4a5d85208a227236f0414d4c25ed9f4d3fa8 | sha256sum -c -) &&
  unzip "$cache/ecs.zip" -d "$cache/v46.0.0-alpha.15+wvcus-linux-x64"
```

Run `./launch-widevine` from this directory. In **Settings → Playback**, select **Play DRM-controlled content**, then close and relaunch the test build. Only then does the runtime ask its component updater to download and register Widevine. To turn it off, clear the setting and relaunch; the downloaded files stay in the test profile. Widevine is not bundled or downloaded by the standard build.

The [Castlabs test player](https://castlabs.github.io/wv-vmp-lab/) checks protected playback without a Netflix account. A passing sample does not guarantee that Netflix or another streaming service accepts the test build. Sign in as usual to test an actual service. The experiment does not change browser identity or service licence checks.

## Site customisation

Open **Settings → Site customisation** to see the rules that match the current page and the other saved rules. Select **Edit** to inspect or change a rule's CSS and JavaScript. **Add rule** starts with the current hostname when a webpage is open. Enter exact hosts and an optional path prefix, or choose **All websites** for a rule such as:

```css
google.ad { display: none; }
```

CSS changes apply to open pages. ATOMIC applies enabled all-websites CSS alongside the first site-specific appearance rule that matches. The moon button controls the site-specific style on that device. JavaScript runs once per matching HTTPS document in an isolated browser context. Reload a page to run changes to its script or clear its previous effects.

Editing a bundled rule saves a personal override. Use **Restore bundled rule** to remove the override. The Guardian masthead rule applies while ad blocking is on for that site. EasyList and EasyPrivacy are managed under **Settings → Privacy**.

To sync edits, select the same trusted cloud-synced folder on each browser. ATOMIC starts a new `atomic-site-rules.json` with your local rules or uses the existing shared file. Changes saved in the editor write to that file while connected. ATOMIC checks for changes every 30 seconds and keeps the last valid copy if the shared file is unavailable. **Disconnect** switches back to the rules saved on this device.

Bundled definitions live in [site-styles.json](resources/styles/site-styles.json). Place bundled CSS and JavaScript beside the manifest and refer to the files with `stylesheet` and `script`. The shared file uses inline `css` and `js` fields, with `["*"]` in `hosts` for an all-websites rule.

## Bookmarks

Use the address-bar star to save the current page. Find bookmarks under the search box on **Home**, the permanent first tab. Press **Ctrl+T** (**Command+T** on macOS) to jump to Home and focus its search box without opening a blank tab. When you visit a bookmarked site, ATOMIC can save its icon for the bookmark tile. Opening a folder replaces the displayed links with that folder's contents. Use **Back** to go up one folder, or use the folder path to jump straight to a parent folder or Home.

Click a bookmark, search, or enter an address on Home to open the result in a new tab. The address bar on a web tab still navigates that tab. To open a background tab, middle-click the bookmark or right-click and choose **Open in new tab**. The context menu also offers **Edit** and **Delete**.

Drag a bookmark or folder between tiles to reorder it. Drop it onto the center of a folder tile to move it inside, or onto a folder in the path above the grid to move it back up. Choose **New folder** to create a folder. Use the pencil next to a tile's title to rename or delete it, or to change a bookmark's web address.

To sync bookmarks using Google Drive, connect the same account with the same
OAuth client in the [ATOMIC Desktop Google Drive app](../Files/README.md#google-drive-without-a-mount) on each device.
In Browser, open **Settings → Passwords → Bookmark sync**, select
**ATOMIC Desktop’s Google Drive** and enable **Sync bookmarks**. Browser stores
bookmark titles, links and folder structure as JSON in **My Drive → ATOMIC Browser Bookmarks**.
It does not use the rclone mount. For another provider, choose the same cloud
folder on each device and select **Other cloud folder** to use its `ATOMIC Bookmarks` subfolder.

Browser merges existing bookmarks and checks for changes every 30 seconds while
open. Edits are saved locally while offline and sync when the connection returns.
If you previously synced through `~/Google Drive`, Browser automatically switches
to the Desktop connection and carries over the bookmarks and sync history saved
in its profile. Update and open Browser on each device to sync edits made there.
The old bookmark folders are not changed: keep them as backups until you’ve
checked your bookmarks. The Desktop Drive connection cannot see files that were
written through the mount unless access to those files was explicitly granted.

## Passwords

Open **Settings → Passwords** to import a CSV exported from Google Password Manager. ATOMIC encrypts the local vault using the operating-system credential store and requires a supported keyring. The CSV contains plaintext passwords. Remove that export after checking the import.

ATOMIC automatically fills a single saved login on a compatible sign-in page in the active tab. It matches the exact HTTPS origin and leaves submission to you. If more than one account matches, use **Choose login** in the toolbar to pick a username. Turn off **Fill a single saved login automatically** in Passwords settings to choose when to fill. The key button also opens the saved logins for the page. Google manages passkeys and live Google vault access in its own service.

**Open Google vault** opens the live Google Password Manager site in your system browser so you can sign in there. Google reserves the private Chrome Sync APIs for its own products. [Google export instructions](https://support.google.com/chrome/answer/13068232) · [Chromium API policy](https://blog.chromium.org/2021/01/limiting-private-api-availability-in.html) · [Google sign-in policy](https://support.google.com/accounts/answer/7675428)

### Optional encrypted cloud folder

1. Choose a folder already synced or mounted by your cloud provider.
2. Enter a vault passphrase of at least 12 characters and select **Sync now**. ATOMIC writes an authenticated, encrypted file named `atomic-vault.encrypted`.
3. At the other device, wait for the folder to finish syncing, select the same folder in ATOMIC, and use the same passphrase.

ATOMIC merges updates and deletions by site and account. For devices backed by a folder-sync service, let the provider finish uploading one device’s changes before syncing from another. Each password sync requires the passphrase. A cloud-provider copy cannot recover that passphrase.

### Mounted Google Drive vault layout

When the selected vault folder is `~/Google Drive` or `~/Google Drive/ATOMIC`,
new vault data goes under `Google Drive/ATOMIC/atomic-vault.encrypted`. Vault
and site customisation sync still use a filesystem folder. To sync site
customisation there, select `Google Drive/ATOMIC` as the trusted folder.

An existing root-level vault stays in use until you move it. After updating
**every device** that syncs the vault, close Browser and sign out of ATOMIC
Desktop on those devices. In Google Drive, **move** the root-level
`atomic-vault.encrypted` into `ATOMIC`; don't copy it or overwrite existing
data. Sign back in after the move is visible on each device. If both locations
contain a vault, sync pauses rather than choosing a copy.

## MCP

1. Open **Settings → AI browsing** and enter an HTTPS origin, such as `https://example.org`.
2. Enable AI browsing and select **Copy MCP client config**. The configuration launches the bundled server with `node` over standard input and output.
3. End the AI session in ATOMIC to revoke access and clear its temporary browsing state.

The tool set includes `list_tabs`, `open_tab`, `navigate_tab`, `go_back`, `read_page`, and `close_tab`. Tools work only on dedicated temporary tabs for the approved origin. The AI session permits same-origin GET and HEAD requests and uses separate cookies and storage. Some sites need other origins for scripts or sign-in and will have limited functionality in AI tabs. The standard browsing session and password vault stay outside the MCP tool scope.

## Project layout

- `sdk/Atomic.Desktop` launches the desktop app and exposes the vault worker used by the Electron process.
- `sdk/Atomic.Vault` contains the reusable C# encrypted-cloud format and merge logic.
- `src` contains the Electron browser, interface, site rule editor, and MCP transport. In ATOMIC, the browser mounts the suite’s shared window controls at the end of the tab row instead of adding a title bar.

Run `npm test` to build the .NET code and test protection, password import, cloud vault merges, site rules, and the local MCP connection. The browser was exercised on Linux. Mobile would need its own UI, browser engine integration, and keyring adapter. The C# cloud vault library is independent of Electron. [Electron platform support](https://www.electronjs.org/docs/latest)

Filters are by [the EasyList authors](https://easylist.to/) and bundled under [CC BY-SA 3.0](resources/filters/CC-BY-SA-3.0.txt). [EasyList licensing](https://easylist.to/pages/licence.html)
