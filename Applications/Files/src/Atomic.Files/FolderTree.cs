namespace Atomic.Files;

internal sealed class FolderTree
{
    private readonly Gio.ListStore roots = Gio.ListStore.New(Gio.FileInfo.GetGType());
    private readonly Gtk.CustomFilter folders;
    private readonly Gtk.CustomSorter names;
    private readonly Gtk.TreeListModel tree;
    private readonly Gtk.SingleSelection selection;
    private readonly Gtk.ListView list;
    private Gio.File? followed;
    private string[] mountUris = [];
    private bool expandPath;
    private uint pendingReveal;

    public FolderTree(Preferences preferences, Action<Gio.File> navigate, Action<Gio.File, Gio.File[]> copy)
    {
        roots.Append(FileSystem.MakeEntry(FileSystem.Home, "Home", "user-home-symbolic", Gio.FileType.Directory));
        roots.Append(FileSystem.MakeEntry(Gio.FileHelper.NewForPath("/"), "File System",
            "drive-harddisk-symbolic", Gio.FileType.Directory));
        folders = Gtk.CustomFilter.New(item => item is Gio.FileInfo entry &&
            entry.GetFileType() == Gio.FileType.Directory && (preferences.ShowHidden || !FileSystem.IsHidden(entry)));
        names = Gtk.CustomSorter.New<Gio.FileInfo>(FileSystem.CompareNames);
        tree = Gtk.TreeListModel.New(roots, false, false, item =>
        {
            var directory = Gtk.DirectoryList.New(FileSystem.Attributes, FileSystem.FileOf((Gio.FileInfo)item));
            directory.Monitored = true;
            return Gtk.SortListModel.New(Gtk.FilterListModel.New(directory, folders), names);
        });
        selection = Gtk.SingleSelection.New(tree);
        selection.Autoselect = false;
        selection.CanUnselect = true;
        selection.Selected = uint.MaxValue;
        list = Gtk.ListView.New(selection, Widgets.Factory(
            item =>
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                row.Append(Gtk.Image.New());
                row.Append(Widgets.EllipsizedLabel());
                var expander = Gtk.TreeExpander.New();
                expander.Child = row;
                FileDragDrop.EnableDrop(expander,
                    () => item.Item is Gtk.TreeListRow treeRow && treeRow.GetItem() is Gio.FileInfo entry
                        ? FileSystem.FileOf(entry) : null,
                    copy);
                return expander;
            },
            (item, widget) =>
            {
                var expander = (Gtk.TreeExpander)widget;
                if (item.Item is not Gtk.TreeListRow row || row.GetItem() is not Gio.FileInfo entry ||
                    expander.Child is not Gtk.Box content || content.GetFirstChild() is not Gtk.Image image ||
                    content.GetLastChild() is not Gtk.Label label)
                    return;
                expander.ListRow = row;
                Widgets.SetIcon(image, entry.GetSymbolicIcon(), "folder-symbolic");
                label.SetText(entry.GetDisplayName());
                expander.TooltipText = entry.GetDisplayName();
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
        var navigable = mounts.Where(mount => FileSystem.IsServer(mount.GetRoot())).ToArray();
        var uris = navigable.Select(mount => mount.GetRoot().GetUri()).ToArray();
        if (mountUris.SequenceEqual(uris))
            return;

        mountUris = uris;
        var entries = navigable.Select(mount => FileSystem.MakeEntry(mount.GetRoot(), mount.GetName(),
            "folder-remote-symbolic", Gio.FileType.Directory)).ToArray();
        roots.Splice(2, roots.GetNItems() - 2, entries, (uint)entries.Length);
        QueueReveal();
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
            for (uint index = 0; children is not null && index < children.GetNItems(); index++)
            {
                var row = parent is null ? tree.GetChildRow(index) : parent.GetChildRow(index);
                if (row?.GetItem() is Gio.FileInfo entry && FileSystem.IsWithin(followed, FileSystem.FileOf(entry)))
                {
                    match = row;
                    break;
                }
            }

            if (match?.GetItem() is not Gio.FileInfo found)
                return;

            if (followed.Equal(FileSystem.FileOf(found)))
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
