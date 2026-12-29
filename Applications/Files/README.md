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

1. In [Google Cloud Console](https://console.cloud.google.com/), enable the
   **Google Drive API** for a project. Set up the OAuth consent screen, and add
   your Google account as a test user if the app is in testing. Create and
   download a **Desktop app** OAuth client JSON file. Don't commit or share it.
2. Open **Google Drive** from the sidebar in Files, under **Go To → Network**,
   or from the ATOMIC app launcher. The saved connection opens in a Files tab.
   For a first connection, choose **Connect…**, select the JSON file and sign in
   using your normal web browser. If Google rejects the default
   browser for sign-in, switch to a supported browser such as Firefox or Chrome
   and try again.
3. Browse Drive folders in the same grid or list view as other locations. Use
   the location bar, Back and Forward, and the usual view and hidden-file
   settings. Find filters filenames in the current Drive folder only.
4. Use **New Folder…**, or use **Upload…** or **Paste** to copy local files into
   Drive. Right-click a file for **Download…** or **Replace…**. Opening a file
   opens a downloaded copy; edits to that copy are not synced back. Downloads
   don't overwrite local files. These operations work with ordinary files and
   folders, not native Google Docs, Sheets or Slides.
5. To manage the saved connection, open **Folder Actions** or right-click the
   **Google Drive** shortcut while browsing Drive. **Test Connection…** uses
   one dummy file. No connection buttons take up space in a connected folder.

ATOMIC Desktop’s Drive service requests Google’s `drive.file` permission, not
whole-Drive access. Files uses that single connection without holding the token. You
can work with files this OAuth client created or has already been granted
access to; the view does not import existing Drive files or folders. An
existing folder named `ATOMIC` does not become accessible by creating another
folder with the same name. The saved sign-in stays in the system keyring;
**Disconnect** removes it from this device, or revoke the app in your Google
Account to remove Google's grant. For external OAuth apps in Google's testing
mode, expect to reconnect when Google expires the testing grant.

Files and [Browser bookmark sync](../Browser/README.md#bookmarks) talk directly
to the Drive service. Browser vault and site customisation sync still use their
selected filesystem folders. When the
legacy rclone mount is present at `~/Google Drive`, Files shows the native
Google Drive shortcut instead of adding a second top-level volume. You can
still browse the legacy folder via **Home** or its path.
