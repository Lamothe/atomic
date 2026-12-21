namespace Atomic.Files;

internal sealed class FolderTree
{
    private readonly Gio.ListStore roots = Gio.ListStore.New(Gio.FileInfo.GetGType());
    private readonly Gio.File trashLocation = Gio.FileHelper.NewForUri(FileSystem.TrashUri);
    private readonly Gtk.CustomFilter folders;
    private readonly Gtk.CustomSorter names;
    private readonly Gtk.TreeListModel tree;
    private readonly Gtk.SingleSelection selection;
    private readonly Gtk.ListView list;
    private Gio.File? followed;
    private IReadOnlyList<Gio.Mount> mounts = [];
    private (string Uri, string Name, bool CanUnmount)[] mountRows = [];
    private bool expandPath;
    private uint pendingReveal;

    public FolderTree(Preferences preferences, Action<Gio.File> navigate, Action<Gio.File, Gio.File[]> copy,
        Action<Gio.Mount> disconnect)
    {
        roots.Append(FileSystem.MakeEntry(FileSystem.Home, "Home", "user-home-symbolic", Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(Gio.FileHelper.NewForPath("/"), "File System",
            "drive-harddisk-symbolic", Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(trashLocation, "Trash", "user-trash-symbolic", Gio.FileType.Directory));
        folders = Gtk.CustomFilter.New(item => item is Gio.FileInfo entry &&
            entry.GetFileType() == Gio.FileType.Directory && (preferences.ShowHidden || !FileSystem.IsHidden(entry)));
        names = Gtk.CustomSorter.New<Gio.FileInfo>(FileSystem.CompareNames);
        tree = Gtk.TreeListModel.New(roots, false, false, item =>
        {
            var location = FileSystem.FileOf((Gio.FileInfo)item);
            if (location.Equal(trashLocation))
                return null;

            var directory = Gtk.DirectoryList.New(FileSystem.Attributes, location);
            directory.Monitored = true;
            return Gtk.SortListModel.New(Gtk.FilterListModel.New(directory, folders), names);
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
                    if (FindMount(item) is { } mount && mount.CanUnmount())
                        disconnect(mount);
                });
                eject.AddCssClass("flat");
                eject.Visible = false;
                row.Append(eject);
                var expander = Gtk.TreeExpander.New();
                expander.Child = row;
                FileDragDrop.EnableDrop(expander, () =>
                {
                    if (item.Item is not Gtk.TreeListRow treeRow || treeRow.GetItem() is not Gio.FileInfo entry)
                        return null;
                    var location = FileSystem.FileOf(entry);
                    return location.Equal(trashLocation) ? null : location;
                }, copy);
                return expander;
            },
            (item, widget) =>
            {
                var expander = (Gtk.TreeExpander)widget;
                if (item.Item is not Gtk.TreeListRow row || row.GetItem() is not Gio.FileInfo entry ||
                    expander.Child is not Gtk.Box content || content.GetFirstChild() is not Gtk.Image image ||
                    image.GetNextSibling() is not Gtk.Label label || content.GetLastChild() is not Gtk.Button eject)
                    return;
                expander.ListRow = row;
                Widgets.SetIcon(image, entry.GetSymbolicIcon(), "folder-symbolic");
                label.SetText(entry.GetDisplayName());
                expander.TooltipText = entry.GetDisplayName();
                eject.Visible = FindMount(item)?.CanUnmount() == true;
                eject.TooltipText = $"Disconnect {entry.GetDisplayName()}";
            },
            widget => ((Gtk.TreeExpander)widget).SetListRow(null)));
        list.AddCssClass("navigation-sidebar");
        list.SingleClickActivate = true;
        list.OnActivate += (_, args) =>
        {
            if (tree.GetRow(args.Position)?.GetItem() is Gio.FileInfo entry)
                navigate(FileSystem.FileOf(entry));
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

    public void UpdateMounts(IReadOnlyList<Gio.Mount> mounts)
    {
        this.mounts = mounts;
        var rows = mounts.Select(mount => (mount.GetRoot().GetUri(), mount.GetName(), mount.CanUnmount())).ToArray();
        if (mountRows.SequenceEqual(rows))
            return;

        var entries = mounts.Select(mount =>
        {
            var location = mount.GetRoot();
            var icon = FileSystem.IsServer(location) ? "folder-remote-symbolic" : "drive-harddisk-symbolic";
            return FileSystem.MakeEntry(location, mount.GetName(), icon, Gio.FileType.Directory);
        }).ToArray();
        roots.Splice(2, (uint)mountRows.Length, entries, (uint)entries.Length);
        mountRows = rows;
        QueueReveal();
    }

    private Gio.Mount? FindMount(Gtk.ListItem item)
    {
        if (item.Item is not Gtk.TreeListRow row || row.GetDepth() != 0 ||
            row.GetItem() is not Gio.FileInfo entry)
            return null;

        var location = FileSystem.FileOf(entry);
        return mounts.FirstOrDefault(mount => mount.GetRoot().Equal(location));
    }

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

                var location = FileSystem.FileOf(entry);
                if (!FileSystem.IsWithin(followed, location) ||
                    (bestMatch is not null && !location.HasPrefix(bestMatch)))
                    continue;

                match = row;
                bestMatch = location;
                if (parent is not null || followed.Equal(location))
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
