namespace Atomic.Files;

internal sealed record SidebarMount(Gio.File? Location, string Name, Gio.Icon? Icon,
    string FallbackIcon, bool IsStorage, Func<Gtk.Window, Task>? Remove, Gio.Volume? UnmountedVolume = null, bool Detachable = false)
{
    public string Key => Location?.GetUri() ?? $"volume:{UnmountedVolume?.GetIdentifier("unix-device")}";
}

internal sealed class FolderTree
{
    private const string FolderAttributes = "standard::name,standard::type,standard::display-name," +
        "standard::is-hidden,standard::is-backup,standard::symbolic-icon";
    private const string BookmarkAttribute = "atomic::bookmark";
    private const string MountAttribute = "atomic::mount";
    private readonly Gio.ListStore roots = Gio.ListStore.New(Gio.FileInfo.GetGType());
    private readonly Gio.File trashLocation = Gio.FileHelper.NewForUri(FileSystem.TrashUri);
    private readonly Gtk.CustomFilter folders;
    private readonly Gtk.CustomSorter names;
    private readonly Gtk.TreeListModel tree;
    private readonly Gtk.SingleSelection selection;
    private readonly Gtk.ListView list;
    private readonly Dictionary<string, (Gio.ListModel Model, int Rows)> visibleChildren = [];
    private readonly Dictionary<Gtk.Widget, Action> unbindChildren = [];
    private Gio.File? followed;
    private Dictionary<string, SidebarMount> mounts = [];
    private (string Key, string Name, bool CanRemove)[] storageRows = [];
    private (string Key, string Name, bool CanRemove)[] otherRows = [];
    private (string Key, string Name, bool CanRemove)[] detachableRows = [];
    private Bookmark[] bookmarkRows = [];
    private bool expandPath;
    private uint pendingReveal;

    public FolderTree(Preferences preferences, Action<Gio.File> navigate, Action<Gio.File, Gio.File[], bool> transfer,
        Action<Gio.Volume> openVolume, Action<SidebarMount> removeMount,
        Action<Gtk.Widget, double, double, Gio.FileInfo, bool, SidebarMount?, bool> showContext)
    {
        roots.Append(FileSystem.MakeEntry(FileSystem.Home, "Home", "user-home-symbolic", Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(Gio.FileHelper.NewForPath("/"), "File System",
            "drive-harddisk-symbolic", Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(BrowserLocation.GoogleDriveRoot, BrowserLocation.GoogleDriveName,
            BrowserLocation.GoogleDriveIcon, Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(trashLocation, "Trash", "user-trash-symbolic", Gio.FileType.Directory));
        folders = Gtk.CustomFilter.New(item => item is Gio.FileInfo entry &&
            entry.GetFileType() == Gio.FileType.Directory && (preferences.ShowHidden || !FileSystem.IsHidden(entry)));
        names = Gtk.CustomSorter.New<Gio.FileInfo>(FileSystem.CompareNames);
        tree = Gtk.TreeListModel.New(roots, false, false, item =>
        {
            var entry = (Gio.FileInfo)item;
            var location = LocationOf(entry);
            if (!HasChildren(location) || IsBookmark(entry))
                return null;

            var model = visibleChildren.TryGetValue(location.GetUri(), out var children) ? children.Model : LoadChildren(location);
            // GTK takes a reference to the returned model. GirCore leaves that reference to the callback.
            GObject.Internal.Object.Ref(((GObject.Object)model).Handle.DangerousGetHandle());
            return model;
        });
        selection = Gtk.SingleSelection.New(tree);
        selection.Autoselect = false;
        selection.CanUnselect = true;
        selection.Selected = uint.MaxValue;
        tree.GetChildRow(0)?.SetExpanded(true);
        list = Gtk.ListView.New(selection, Widgets.Factory(
            item =>
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                row.Append(Gtk.Image.New());
                var label = Widgets.EllipsizedLabel();
                label.Hexpand = true;
                row.Append(label);
                var eject = Widgets.IconButton("media-eject-symbolic", "Disconnect", () =>
                {
                    if (item.Item is Gtk.TreeListRow row && row.GetItem() is Gio.FileInfo entry &&
                        FindMount(entry) is { Remove: not null } mount)
                        removeMount(mount);
                });
                eject.AddCssClass("flat");
                eject.Visible = false;
                row.Append(eject);
                var expander = Gtk.TreeExpander.New();
                expander.Child = row;
                var rightClick = Gtk.GestureClick.New();
                rightClick.Button = 3;
                rightClick.OnPressed += (_, args) =>
                {
                    if (expander.ListRow is { } treeRow && treeRow.GetItem() is Gio.FileInfo entry)
                        showContext(expander, args.X, args.Y, entry, treeRow.GetDepth() == 0, FindMount(entry), IsBookmark(entry));
                };
                expander.AddController(rightClick);
                FileDragDrop.EnableDrop(expander, (_, _) =>
                {
                    if (item.Item is not Gtk.TreeListRow treeRow || treeRow.GetItem() is not Gio.FileInfo entry)
                        return null;
                    var location = LocationOf(entry);
                    return HasChildren(location) ? new FileDragDrop.Destination(location, expander) : null;
                }, transfer);
                return expander;
            },
            (item, widget) =>
            {
                var expander = (Gtk.TreeExpander)widget;
                if (item.Item is not Gtk.TreeListRow row || row.GetItem() is not Gio.FileInfo entry ||
                    expander.Child is not Gtk.Box content || content.GetFirstChild() is not Gtk.Image image ||
                    image.GetNextSibling() is not Gtk.Label label || content.GetLastChild() is not Gtk.Button eject)
                    return;
                var mount = FindMount(entry);
                var location = LocationOf(entry);
                BindChildren(expander, row, IsBookmark(entry) ? null : location);
                Widgets.SetIcon(image, entry.GetSymbolicIcon(), "folder-symbolic");
                label.SetText(entry.GetDisplayName());
                expander.TooltipText = mount?.UnmountedVolume is not null
                    ? $"Mount {entry.GetDisplayName()}" : IsBookmark(entry) ? location?.GetParseName() : entry.GetDisplayName();
                eject.Visible = mount?.Remove is not null;
                eject.TooltipText = $"{(mount?.IsStorage == true ? "Eject" : "Disconnect")} {entry.GetDisplayName()}";
            },
            widget =>
            {
                ((Gtk.TreeExpander)widget).SetListRow(null);
                if (unbindChildren.Remove(widget, out var unbind))
                    unbind();
            }));
        list.AddCssClass("navigation-sidebar");
        list.SingleClickActivate = true;
        list.OnActivate += (_, args) =>
        {
            if (tree.GetRow(args.Position)?.GetItem() is not Gio.FileInfo entry)
                return;
            if (FindMount(entry)?.UnmountedVolume is { } volume)
                openVolume(volume);
            else if (LocationOf(entry) is { } location)
                navigate(location);
        };
        list.OnMap += (_, _) => QueueReveal();
        list.OnUnmap += (_, _) =>
        {
            if (pendingReveal != 0)
                GLib.Source.Remove(pendingReveal);
            pendingReveal = 0;
        };
        tree.OnItemsChanged += (_, args) =>
        {
            if (expandPath || args.Added != 0)
                QueueReveal();
        };
        Widget = Widgets.Scroll(list);
    }

    public Gtk.Widget Widget { get; }

    private bool HasChildren([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Gio.File? location) =>
        location is not null && !location.Equal(trashLocation) && !BrowserLocation.IsGoogleDriveRoot(location);

    private Gio.ListModel LoadChildren(Gio.File location)
    {
        var directory = Gtk.DirectoryList.New(FolderAttributes, location);
        directory.Monitored = true;
        return Gtk.SortListModel.New(Gtk.FilterListModel.New(directory, folders), names);
    }

    private void BindChildren(Gtk.TreeExpander expander, Gtk.TreeListRow row, Gio.File? location)
    {
        if (!HasChildren(location))
        {
            expander.HideExpander = true;
            expander.ListRow = row;
            return;
        }

        var uri = location.GetUri();
        if (!visibleChildren.TryGetValue(uri, out var visible))
            visible = (row.GetChildren() ?? LoadChildren(location), 0);
        var children = visible.Model;
        visibleChildren[uri] = (children, visible.Rows + 1);
        void UpdateExpander(Gio.ListModel _, Gio.ListModel.ItemsChangedSignalArgs __) =>
            expander.HideExpander = children.GetNItems() == 0;

        children.OnItemsChanged += UpdateExpander;
        expander.HideExpander = children.GetNItems() == 0;
        expander.ListRow = row;
        unbindChildren[expander] = () =>
        {
            children.OnItemsChanged -= UpdateExpander;
            var current = visibleChildren[uri];
            if (current.Rows == 1)
                visibleChildren.Remove(uri);
            else
                visibleChildren[uri] = (children, current.Rows - 1);
        };
    }

    public void Follow(Gio.File? location)
    {
        if (location?.HasUriScheme("trash") == true)
            location = trashLocation;
        if (location is not null && followed is not null && location.Equal(followed))
            return;
        followed = location;
        selection.Selected = uint.MaxValue;
        expandPath = true;
        QueueReveal();
    }

    public void UpdateHidden()
    {
        folders.Changed(Gtk.FilterChange.Different);
        QueueReveal();
    }

    private static bool IsBookmark(Gio.FileInfo entry) => entry.HasAttribute(BookmarkAttribute);

    public void UpdateBookmarks(IReadOnlyList<Bookmark> bookmarks)
    {
        if (bookmarkRows.SequenceEqual(bookmarks))
            return;

        // Bookmarks are shortcuts, so simply listing the sidebar never browses their targets.
        var entries = bookmarks.Select(bookmark =>
        {
            var location = Gio.FileHelper.NewForUri(bookmark.Uri);
            var entry = FileSystem.MakeEntry(location, bookmark.Name,
                FileSystem.IsServer(location) ? "folder-remote-symbolic" : "bookmark-new-symbolic", Gio.FileType.Directory);
            entry.SetAttributeBoolean(BookmarkAttribute, true);
            return entry;
        }).ToArray();
        if (followed?.GetUri() is { } uri && bookmarks.Any(bookmark => bookmark.Uri == uri) &&
            !bookmarkRows.Any(bookmark => bookmark.Uri == uri))
            expandPath = true;
        var start = roots.GetNItems() - (uint)(detachableRows.Length + 1 + bookmarkRows.Length);
        roots.Splice(start, (uint)bookmarkRows.Length, entries, (uint)entries.Length);
        bookmarkRows = bookmarks.ToArray();
        QueueReveal();
    }

    public void UpdateMounts(SidebarMount[] storage, SidebarMount[] others)
    {
        mounts = storage.Concat(others).ToDictionary(mount => mount.Key, StringComparer.Ordinal);
        var detachable = storage.Where(mount => mount.Detachable).ToArray();
        var fixedStorage = storage.Where(mount => !mount.Detachable).ToArray();
        // Work from the end so splicing one group doesn't change the indices of earlier groups.
        UpdateMountRows(roots.GetNItems() - (uint)detachableRows.Length, detachable, ref detachableRows);
        UpdateMountRows((uint)storageRows.Length + 2, others, ref otherRows);
        UpdateMountRows(0, fixedStorage, ref storageRows);
        QueueReveal();
    }

    private void UpdateMountRows(uint start, SidebarMount[] mounts, ref (string Key, string Name, bool CanRemove)[] previous)
    {
        var rows = mounts.Select(mount => (mount.Key, mount.Name, mount.Remove is not null)).ToArray();
        if (previous.SequenceEqual(rows))
            return;

        var entries = mounts.Select(mount =>
        {
            var entry = mount.Location is { } location
                ? FileSystem.MakeEntry(location, mount.Name, mount.FallbackIcon, Gio.FileType.Directory)
                : Gio.FileInfo.New();
            if (mount.Location is null)
            {
                entry.SetDisplayName(mount.Name);
                entry.SetFileType(Gio.FileType.Mountable);
            }
            entry.SetSymbolicIcon(mount.Icon ?? Gio.ThemedIcon.New(mount.FallbackIcon));
            entry.SetAttributeString(MountAttribute, mount.Key);
            return entry;
        }).ToArray();
        roots.Splice(start, (uint)previous.Length, entries, (uint)entries.Length);
        previous = rows;
    }

    private SidebarMount? FindMount(Gio.FileInfo entry) => entry.GetAttributeString(MountAttribute) is { } key
        ? mounts.GetValueOrDefault(key) : null;

    private Gio.File? LocationOf(Gio.FileInfo entry) => entry.HasAttribute(MountAttribute)
        ? FindMount(entry)?.Location : FileSystem.FileOf(entry);

    private void QueueReveal()
    {
        if (pendingReveal != 0 || followed is null || !list.GetMapped())
            return;

        pendingReveal = GLib.Functions.IdleAdd(200, () =>
        {
            pendingReveal = 0;
            Reveal();
            return false;
        });
    }

    private void Reveal()
    {
        if (followed is null)
            return;

        Gtk.TreeListRow? parent = null;
        while (true)
        {
            var children = parent is null ? roots : parent.GetChildren();
            Gtk.TreeListRow? match = null;
            Gio.File? bestMatch = null;
            for (uint index = 0; children is not null && index < children.GetNItems(); index++)
            {
                var row = parent is null ? tree.GetChildRow(index) : parent.GetChildRow(index);
                if (row?.GetItem() is not Gio.FileInfo entry)
                    continue;

                var location = LocationOf(entry);
                if (location is null)
                    continue;

                var exact = followed.Equal(location);
                if (IsBookmark(entry))
                {
                    if (!exact)
                        continue;
                    // Prefer the shortcut to a matching mount or built-in root.
                    match = row;
                    bestMatch = location;
                    break;
                }
                if (!FileSystem.IsWithin(followed, location) ||
                    (bestMatch is not null && !location.HasPrefix(bestMatch)))
                    continue;

                match = row;
                bestMatch = location;
                if (parent is not null)
                    break;
            }

            if (match is null || bestMatch is null)
                return;

            if (followed.Equal(bestMatch))
            {
                var position = match.GetPosition();
                selection.Selected = position;
                if (expandPath)
                    list.ScrollTo(position, Gtk.ListScrollFlags.None, null);
                expandPath = false;
                return;
            }

            if (expandPath)
                match.Expanded = true;
            parent = match;
        }
    }
}
