# ATOMIC Files

ATOMIC Files is a C# file manager for Linux. It uses GTK 4 and libadwaita and is built by the ATOMIC suite installer. The default Files taskbar pin prefers ATOMIC Files when its launcher is installed.

## Run from a checkout

Install the .NET 10 SDK, GTK 4, libadwaita and GVfs. On Fedora, install `gvfs-smb` for SMB and `gvfs-fuse` so other apps can access files on mounted shares.

```sh
dotnet run --project Applications/Files/src/Atomic.Files -- /path/to/folder
```

Run `Applications/Files/stage.sh /path/to/stage` to publish Files and stage its launcher independently of the rest of the suite. The staged executable is `release/bin/local.atomic.Files`.

## Browse and connect

- The left sidebar switches between **Folders** and **Places**. Folders follows the active tab and shows mounted network shares alongside Home and File System.
- Use **Places → Network** to browse locations discovered by GVfs. Use **Connect to Server** or **Ctrl+K** to enter an address such as `smb://server/share`, `sftp://server/folder` or `davs://server/path`. GTK handles server authentication. Mounted shares appear under **Mounted Locations** in Places, where you can disconnect them.
- Use **Ctrl+L** for a path or URI, **Ctrl+T** for a new tab, **Ctrl+F** to search, and **Ctrl+H** to show hidden files.
- Drag a file onto a folder in the sidebar or file view to copy it there. Use **Cut** and **Paste** to move files.

Search descends into local folders. A network search filters the current folder. The available server protocols and remote file operations depend on the installed GVfs backends and server permissions. ATOMIC Files stores its bookmarks and display preferences under `${XDG_CONFIG_HOME:-$HOME/.config}/atomic/files/`.
