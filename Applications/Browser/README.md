# ATOMIC Browser

ATOMIC is a desktop Chromium browser with a .NET 10 host, an Electron interface, built-in ad and tracker blocking, a password vault, trusted plugins, and a local MCP server.

## Run the desktop app

Use Node.js 24 or later and the .NET 10 SDK. On Linux, use a graphical session and unlock your system keyring to import or fill passwords.

```sh
npm ci
npm run setup
npm run build:plugins
npm start
```

`npm run setup` installs the pinned Electron runtime. `npm run build:plugins` is needed for C# plugins and their sample. JavaScript and TypeScript plugins can run after setup. The prepared Linux workspace already has the dependencies and both sample plugin runtimes built. From this directory, run `./launch-atomic` on Linux or `npm start` to build and launch through .NET.

Open **ATOMIC Browser** from the application menu after installing the suite or the prepared workspace launcher.

## Browse and adjust protection

Searches from the start page and address bar use DuckDuckGo. ATOMIC ships with EasyList and EasyPrivacy and uses filter-list exceptions to preserve site features where possible. The shield reports blocked requests and can pause protection for the current registrable domain, including its subdomains. **Settings → Privacy** provides an ads-only mode, paused sites, and a manual filter update. Filter updates contact EasyList when selected.

Links opened in background tabs start loading when you first select the tab, so media cannot autoplay in an unseen tab.

ATOMIC keeps regular browsing data in a local Chromium profile. Its app code includes no usage analytics or account sign-in. Websites and services you visit can still receive your browsing requests. The first release uses an explicitly installed Electron version, with security updates applied by updating the application dependencies.

Use the page zoom control or **Ctrl +**, **Ctrl −**, and **Ctrl 0** to zoom in, out, or reset. Use **Command** on macOS. ATOMIC remembers the zoom for each site. Guardian crosswords, Connections, and Strands open in dark mode. Use the moon button to switch between dark mode and the site's appearance. ATOMIC remembers each site's choice.

## Site customisations

**Settings → Appearance** lists each rule's ID, sites, type, source and enabled state. The register includes the site-specific rules ATOMIC ships, such as the Guardian masthead fix. EasyList and EasyPrivacy are maintained under **Settings → Privacy**.

To share rules across ATOMIC Browsers, choose the same cloud-synced folder on each device under **Settings → Appearance → Choose shared folder**. ATOMIC creates `atomic-site-rules.json` if needed and checks it every 30 seconds. Use **Show rule file** to find it and edit it in a text editor. **Reload rules** checks it immediately. ATOMIC keeps the last valid copy on each device for offline use. Choose **Disconnect** to return to bundled rules on that device.

Add a rule to the shared file as follows. Keep the ID stable when updating a rule. A shared rule with the same ID as a bundled rule takes its place. Removing the shared entry restores the bundled rule if one exists. Keep the same browser release on each device for matching bundled rules. The moon button's per-site choice is saved separately on each device.

```json
{
  "version": 1,
  "rules": [
    {
      "id": "example-reading",
      "label": "Use a comfortable reading width",
      "hosts": ["example.org"],
      "pathPrefix": "/reading",
      "css": "article { max-width: 70ch; margin-inline: auto; }"
    }
  ]
}
```

Each rule has one payload, `css`, `js`, or `cosmeticSelector`. Use lowercase, exact hosts for appearance CSS and JavaScript. An optional `pathPrefix` matches a page and its descendants. Put specific appearance rules before broader ones because the first matching appearance rule controls the moon button. Rules default to enabled. Set `enabledByDefault` to `false` to start a rule disabled. A `cosmeticSelector` hides matching elements for the listed domains and their subdomains while the shield is on. CSS changes apply to open pages. JavaScript runs once per matching page document on HTTPS, in an isolated browser context. Reload a page to apply JavaScript edits or clear the previous script's effects. Use only a shared folder whose writers you trust with matching webpages.

Bundled definitions live in [site-styles.json](resources/styles/site-styles.json). Place bundled CSS and JavaScript files beside the manifest and refer to them with `stylesheet` and `script` respectively.

## Bookmarks

Use the address-bar star to save the current page. Open a new tab to find bookmarks under the search box. When you visit a bookmarked site, ATOMIC can save its icon for the bookmark tile. Opening a folder replaces the displayed links with that folder's contents. Use the folder path to return to a parent folder.

Drag a bookmark or folder between tiles to reorder it. Drop it onto the center of a folder tile to move it inside, or onto a folder in the path above the grid to move it back up. Choose **New folder** to create a folder. Use the pencil next to a tile's title to rename or delete it, or to change a bookmark's web address.

To sync bookmarks, choose the same cloud folder on both devices under
**Settings → Passwords**, then enable **Sync bookmarks through the cloud folder**.
ATOMIC merges existing bookmarks on the first sync and checks for changes every
30 seconds while the browser is open. Offline changes sync when the folder
becomes available again. Bookmark titles, links, and folder structure are stored
as JSON in `ATOMIC Bookmarks` inside the selected cloud folder.

## Passwords

Open **Settings → Passwords** to import a CSV exported from Google Password Manager. ATOMIC encrypts the local vault using the operating-system credential store and requires a supported keyring. The CSV contains plaintext passwords. Remove that export after checking the import.

ATOMIC automatically fills a single saved login on a compatible sign-in page in the active tab. It matches the exact HTTPS origin and leaves submission to you. If more than one account matches, use **Choose login** in the toolbar to pick a username. Turn off **Fill a single saved login automatically** in Passwords settings to choose when to fill. The key button also opens the saved logins for the page. Google manages passkeys and live Google vault access in its own service.

**Open Google vault** opens the live Google Password Manager site in your system browser so you can sign in there. Google reserves the private Chrome Sync APIs for its own products. [Google export instructions](https://support.google.com/chrome/answer/13068232) · [Chromium API policy](https://blog.chromium.org/2021/01/limiting-private-api-availability-in.html) · [Google sign-in policy](https://support.google.com/accounts/answer/7675428)

### Optional encrypted cloud folder

1. Choose a folder already synced or mounted by your cloud provider.
2. Enter a vault passphrase of at least 12 characters and select **Sync now**. ATOMIC writes an authenticated, encrypted file named `atomic-vault.encrypted`.
3. At the other device, wait for the folder to finish syncing, select the same folder in ATOMIC, and use the same passphrase.

ATOMIC merges updates and deletions by site and account. For devices backed by a folder-sync service, let the provider finish uploading one device’s changes before syncing from another. Each password sync requires the passphrase. A cloud-provider copy cannot recover that passphrase.

## Plugins

Use **Settings → Plugins** and select **Add JavaScript sample** to try the API. For an installed plugin, open an ordinary webpage, select **Run**, and copy the result if needed. Plugins run in a separate OS process with your user permissions. Install modules you trust.

A JavaScript or TypeScript plugin exports one object. ATOMIC passes the page title and origin to its `run` method when you select **Run**.

```ts
export default {
  id: 'yourname.page-origin',
  name: 'Show current origin',
  description: 'Displays the page origin.',
  run(page: { title: string; origin: string }) {
    return page.origin;
  }
};
```

Use `.mjs` for JavaScript or `.mts` for TypeScript. Node runs TypeScript using native type stripping. Build TypeScript features that require code generation to JavaScript first. C# plugins implement `IAtomicPlugin` from `sdk/Atomic.PluginSdk` and target .NET 10. Build a managed DLL and keep its private dependencies beside it. A working C# example is in `sdk/samples/PageTitle`.

## MCP

1. Open **Settings → AI browsing** and enter an HTTPS origin, such as `https://example.org`.
2. Enable AI browsing and select **Copy MCP client config**. The configuration launches the bundled server with `node` over standard input and output.
3. End the AI session in ATOMIC to revoke access and clear its temporary browsing state.

The tool set includes `list_tabs`, `open_tab`, `navigate_tab`, `go_back`, `read_page`, and `close_tab`. Tools work only on dedicated temporary tabs for the approved origin. The AI session permits same-origin GET and HEAD requests and uses separate cookies and storage. Some sites need other origins for scripts or sign-in and will have limited functionality in AI tabs. The standard browsing session and password vault stay outside the MCP tool scope.

## Project layout

- `sdk/Atomic.Desktop` launches the desktop app and exposes the vault worker used by the Electron process.
- `sdk/Atomic.Vault` contains the reusable C# encrypted-cloud format and merge logic.
- `sdk/Atomic.PluginSdk` and `sdk/Atomic.PluginHost` define and run C# plugins.
- `src` contains the Electron browser, interface, JavaScript plugin runner, and MCP transport. The browser uses the suite’s shared WindowChrome for the tab-row window controls.

Run `npm test` to build the .NET code and test protection, password import, cloud vault merges, plugins, and the local MCP connection. The browser was exercised on Linux. Mobile would need its own UI, browser engine integration, and keyring adapter. The C# cloud vault library is independent of Electron. [Electron platform support](https://www.electronjs.org/docs/latest)

Filters are by [the EasyList authors](https://easylist.to/) and bundled under [CC BY-SA 3.0](resources/filters/CC-BY-SA-3.0.txt). [EasyList licensing](https://easylist.to/pages/licence.html)
