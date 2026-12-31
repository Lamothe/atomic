# ATOMIC Files

ATOMIC Files is a C# file manager for Linux. It uses GTK 4 and libadwaita and is built by the ATOMIC suite installer. The default Files taskbar pin prefers ATOMIC Files when its launcher is installed.

## Run from a checkout

Install the .NET 10 SDK, GTK 4, libadwaita and GVfs. The Google Drive feature also uses the system keyring and Fedora’s `libsecret` package. On Fedora, install `gvfs-smb` for SMB and `gvfs-fuse` so other apps can access files on mounted shares.

```sh
dotnet run --project Applications/Files/src/Atomic.Files -- /path/to/folder
```

Run `Applications/Files/stage.sh /path/to/stage` to publish Files and stage its launcher independently of the rest of the suite. The staged executable is `release/bin/atomic-files`.

## Browse and connect

- The left sidebar shows the folder tree and follows the active tab. **File System** is the root (`/`). Storage appears by volume label where available, without separate `/home` or `/boot` rows. Fixed storage appears above **Home**; detachable drives appear below **Trash**, even before mounting. Click an unmounted drive to mount and open it. Right-click removable media and choose **Eject** when supported; Files uses the system eject or safe removal operation, or unmounts that filesystem if that is the only available operation. Network and virtual mounts keep their existing location below **File System**.
- Use **Main Menu → Go To → Network** to browse locations discovered by GVfs. Use **Connect to Server** or **Ctrl+K** to enter an address such as `smb://server/share`, `sftp://server/folder` or `davs://server/path`. GTK handles server authentication. Bookmarks, recent servers, starred files, and Trash are also under **Go To**.
- Right-click a folder or network share and choose **Add Bookmark** or **Remove Bookmark**. **Ctrl+D** toggles the bookmark for the folder you’re in. Bookmarks appear at the top level of the sidebar, immediately above **Trash**, even when a share is disconnected. Right-click a bookmark to rename or remove the shortcut without changing the folder.
- Start typing, click **Find** beside the location bar, or press **Ctrl+F** to search the current folder and its subfolders. **Find Filters** narrows matches by file type, modified date, and text matching. List results show their containing folder. Press **Esc** to return to the folder listing.
- Use **Custom Date Range…** to choose dates from a calendar. Use **More File Types…** to find a type by name, description, extension, or MIME type.
- Find uses GNOME LocalSearch when available and streams matches from unindexed folders and network shares. **Content & Filename** searches indexed document contents and UTF-8 text files up to 1 MiB. Find follows **Show Hidden Files**.
- Use **Ctrl+L** for a path or URI, **Ctrl+T** for a new tab, and **Ctrl+H** to show hidden files.
- **Copy Full Path** on a selected file or folder (or in the sidebar) copies its full path — one per line when several items are selected — instead of copying the items themselves. The **view-more** menu at the right of the location bar offers the same for the current folder. Clicking the empty space after the location crumbs also switches the location bar to a text entry for the full path, as in GNOME Files.
- Drag files onto a highlighted folder in the sidebar, file view, or location bar. Drops within the same local filesystem move files. Hold **Ctrl** to copy. Drops across filesystems and drops from other apps copy files.
- Copies and moves show a progress panel at the bottom of the window, with the current file and its byte progress when available. Transfers keep running if you close all Files windows. Reopen Files to see active transfers, or leave it closed to get a desktop notification when they finish. Transfers do not survive signing out or stopping the app process.
- Right-click a local ZIP file and choose **Extract** to unpack it into a new folder beside the archive. Right-click a local folder and choose **Compress** to create a ZIP beside it, with the folder and its contents inside. Files adds a number if the output name already exists. Folders containing symbolic links or special files cannot be compressed.
- List and grid views show image and video thumbnails for local files as you browse.
- In list view, click **Name**, **Size**, **Type**, or **Modified** to sort by that column. Click the same heading again to reverse the order. Folders stay above files.
- **Open in Terminal** opens the current local folder in ATOMIC Terminal when it is installed, falling back to the system terminal.
- Double-clicking a binary executable file (an ELF program or AppImage with its executable bit set) runs the file itself. **Open With…** instead asks which application to use, and its **Choose Another Application…** button lets you browse for an executable binary, script or `.desktop` launcher. Selecting it adds it to **Open With**. Choose **Open** to launch it and remember it as an option, or **Set as Default** to make it the default for that file type and open the file.

The available server protocols and remote file operations depend on the installed GVfs backends and server permissions. ATOMIC Files stores its bookmarks and display preferences under `${XDG_CONFIG_HOME:-$HOME/.config}/atomic/files/`.

## Google Drive without a mount

Open **Google Drive** from the Files sidebar, the **Go To** menu, or the ATOMIC
app launcher. Expand **Google Drive** in the sidebar to browse folders and
subfolders; the tree follows the folder open in the current tab.
Existing connections are **Limited access**: Google’s `drive.file`
permission shows only items created by or explicitly authorised for the ATOMIC
OAuth client. It is not an ATOMIC folder allow-list.

To browse existing files and folders throughout **My Drive**:

1. Choose **Folder Actions → Browse My Drive (Read-only)…** and approve the
   new access in Google. If Files already has the limited connection, this
   reuses its Desktop OAuth client; it does not replace the existing grant.
2. Browse the usual grid or list. You can open downloaded copies of regular
   files or open Google Docs, Sheets, Slides and shortcuts in your browser.
   Find filters filenames in the current Drive folder. This is the **My Drive**
   tree, not a separate view of Shared drives or Shared with me.
3. **Turn Off Read-only Browsing…** clears only the saved read-only grant from
   this device. Files returns to limited access if previously connected.
   To revoke access from Google’s side, use your Google Account settings.
   Browser sync can use only its dedicated Browser endpoints, never the
   read-only grant, regardless of which mode Files displays.

If setting up a new connection, first enable **Google Drive API** in [Google
Cloud Console](https://console.cloud.google.com/), configure OAuth consent and
create a **Desktop app** OAuth client. Add your account as a test user if the
app is in testing. Download the JSON to supply to Files; do not commit or share
it. If Google rejects the default browser for sign-in, try a supported browser
such as Firefox or Chrome. Google classifies `drive.readonly` as a restricted
scope; your project and account must be allowed to grant it. Google can expire
external test-app grants; reconnect when prompted.

Limited access supports **New Folder…**, **Upload…**, **Paste**, **Download…**
and **Replace…** for authorised files and folders. Opening a regular file
opens a downloaded copy; edits to the copy are not synced back. Downloads do
not overwrite local files. **Test Connection…** uses one dummy file and is
available in limited access only.

Files and [Browser sync](../Browser/README.md#atomic-desktop-integration)
talk directly to the Drive service. Browser uses no mount to sync bookmarks,
site rules or its encrypted password vault. When the legacy rclone mount is
present at `~/Google Drive`, Files shows the native
Google Drive shortcut instead of adding a second top-level volume. You can
still browse the legacy folder via **Home** or its path.

### Browser password sharing

**Folder Actions → Browser Password Sync…** manages private password sharing
for integrated ATOMIC Browser. It uses the separate **Limited Access**
connection and is available even while Files is browsing My Drive read-only.
Files still cannot upload or change files in its read-only view. Set a vault
passphrase on the first device and enter the
same passphrase on the others. An existing encrypted Browser vault on Drive
requires its original passphrase. Keep it somewhere safe; it cannot be
recovered from Drive.

Desktop remembers the passphrase in this device’s system keyring and sends
only the encrypted vault to Drive. Browser must have **Integrate with ATOMIC
Desktop** enabled and be open for local logins to sync. **Turn Off on This
Device** removes the stored passphrase without deleting either the local
passwords or the Drive vault.
