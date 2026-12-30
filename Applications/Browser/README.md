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

Rules are stored locally unless you enable Desktop integration and select
**Sync via Desktop Drive** under **Settings → Site customisation**. If there is
no shared registry, Browser starts one from this profile. Otherwise, existing
Drive rules take precedence and a copy of different local rules stays in your
profile. Only connect an account you trust: shared rules can run JavaScript on
matching pages. Browser checks for changes every 30 seconds and keeps the last
valid copy if Drive is unavailable. Disconnect rule sync to edit locally when
Drive is unavailable. If you edit rules while running standalone with rule sync
paused, Browser keeps those edits when you return to ATOMIC Desktop; disconnect
and reconnect if you want to resume using the Drive registry.

Bundled definitions live in [site-styles.json](resources/styles/site-styles.json). Place bundled CSS and JavaScript beside the manifest and refer to the files with `stylesheet` and `script`. The shared file uses inline `css` and `js` fields, with `["*"]` in `hosts` for an all-websites rule.

## Bookmarks

Use the address-bar star to save the current page. Find bookmarks under the search box on **Home**, the permanent first tab. Press **Ctrl+T** (**Command+T** on macOS) to jump to Home and focus its search box without opening a blank tab. When you visit a bookmarked site, ATOMIC can save its icon for the bookmark tile. Opening a folder replaces the displayed links with that folder's contents. Use **Back** to go up one folder, or use the folder path to jump straight to a parent folder or Home.

Click a bookmark, search, or enter an address on Home to open the result in a new tab. The address bar on a web tab still navigates that tab. To open a background tab, middle-click the bookmark or right-click and choose **Open in new tab**. The context menu also offers **Edit** and **Delete**.

Drag a bookmark or folder between tiles to reorder it. Drop it onto the center of a folder tile to move it inside, or onto a folder in the path above the grid to move it back up. Choose **New folder** to create a folder. Use the pencil next to a tile's title to rename or delete it, or to change a bookmark's web address.

### Optional ATOMIC Desktop integration

Browser runs on other desktops and keeps its profile on this device by default.
On ATOMIC Desktop, enable **Settings → Sync → Enable ATOMIC Desktop integration**,
then close and reopen Browser. Connect the same Google account with the same
OAuth client on each device using **Limited access** in the
[ATOMIC Desktop Google Drive app](../Files/README.md#google-drive-without-a-mount).
A read-only connection by itself cannot sync Browser data.

Enable **Sync bookmarks via Desktop Drive** in **Settings → Sync**. Browser
stores titles, links and folder structure in **My Drive → ATOMIC Browser
Bookmarks**. It merges existing bookmarks and checks for changes every 30
seconds. If Drive is unavailable, bookmark edits stay local and sync later.
Previously enabled bookmark sync resumes when Desktop integration is enabled,
using the bookmark history already saved in this profile.

Turning off integration takes effect when you reopen Browser. Bookmarks, logins
and the last loaded site rules remain available locally. Running on another
desktop pauses integration even if it was enabled in the profile. History,
cookies and tabs always stay on this device.

## Passwords

Open **Settings → Passwords** to import a CSV exported from Google Password Manager. ATOMIC encrypts the local vault using the operating-system credential store and requires a supported keyring. The CSV contains plaintext passwords. Remove that export after checking the import.

ATOMIC automatically fills a single saved login on a compatible sign-in page in the active tab. It matches the exact HTTPS origin and leaves submission to you. If more than one account matches, use **Choose login** in the toolbar to pick a username. Turn off **Fill a single saved login automatically** in Passwords settings to choose when to fill. The key button also opens the saved logins for the page. Google manages passkeys and live Google vault access in its own service.

**Open Google vault** opens the live Google Password Manager site in your system browser so you can sign in there. Google reserves the private Chrome Sync APIs for its own products. [Google export instructions](https://support.google.com/chrome/answer/13068232) · [Chromium API policy](https://blog.chromium.org/2021/01/limiting-private-api-availability-in.html) · [Google sign-in policy](https://support.google.com/accounts/answer/7675428)

### Optional encrypted password sync

With Desktop integration enabled, open **Settings → Passwords → Encrypted
password sync**. Enter a vault passphrase of at least 12 characters and select
**Sync now**. Use the same passphrase on each device. Browser merges logins
and deletions by site and account. Only an encrypted file is sent to the Desktop
Drive service; the passphrase and plaintext logins are not sent. Avoid syncing
passwords from two devices at the same time.

The vault and shared rules live in **My Drive → ATOMIC Browser Sync**, as
`atomic-vault.encrypted` and `atomic-site-rules.json` respectively. No mount is
required. Integration also makes the ATOMIC Desktop login vault available if
that broker is unlocked; its backing file is local to the Desktop, separate
from Browser’s manual encrypted password sync.

### Moving from a shared folder

- **Bookmarks:** Browser uses the bookmarks and sync history already in the
  profile, without reading the old folder. Open Browser on each device that has
  edits you want to bring across.
- **Site rules:** Browser brings across its last valid shared rule cache. If a
  newer copy exists only in the old folder, use **Settings → Site customisation
  → Import rule file** to import the trusted `atomic-site-rules.json` before
  connecting rule sync. To seed a new shared registry, connect from the device
  with the rules you want to share first.
- **Passwords:** If the old vault contains logins missing from the local
  profile, use **Settings → Passwords → Import an encrypted ATOMIC vault**.
  Enter the original credential and choose the old `atomic-vault.encrypted`
  (often under `Google Drive/ATOMIC`). You can also download a copy through
  Files. Only Browser logins are imported; the source vault is not modified.
  If you used the separate login-unlocked Desktop broker, see
  [Desktop vault storage](../../packaging/vault-design.md#current-storage).

Keep the old files as backups until you have checked the migrated data.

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
