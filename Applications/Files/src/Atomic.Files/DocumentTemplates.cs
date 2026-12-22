namespace Atomic.Files;

internal static class DocumentTemplates
{
    internal static Gio.Menu Menu()
    {
        var menu = Widgets.Menu([("Empty Document…", "new-document")]);
        if (Root() is { } root)
        {
            var templates = Read(root);
            if (templates.GetNItems() > 0)
                menu.AppendSection(null, templates);
        }
        return menu;
    }

    internal static Gio.File? Resolve(string uri)
    {
        var file = Gio.FileHelper.NewForUri(uri);
        return Root() is { } root && file.HasPrefix(root) ? file : null;
    }

    private static Gio.File? Root()
    {
        var location = GLib.Functions.GetUserSpecialDir(GLib.UserDirectory.DirectoryTemplates);
        if (string.IsNullOrEmpty(location))
            return null;
        var root = Gio.FileHelper.NewForPath(location);
        return root.Equal(FileSystem.Home) ? null : root;
    }

    private static Gio.Menu Read(Gio.File folder)
    {
        var entries = new List<(Gio.File File, string Name, Gio.FileType Type)>();
        try
        {
            using var children = folder.EnumerateChildren("standard::name,standard::display-name,standard::type," +
                "standard::is-hidden,standard::is-backup", Gio.FileQueryInfoFlags.NofollowSymlinks, null);
            while (children.NextFile(null) is { } info)
            {
                using (info)
                {
                    if (!FileSystem.IsHidden(info) && info.GetFileType() is Gio.FileType.Regular or Gio.FileType.Directory)
                        entries.Add((children.GetChild(info), info.GetDisplayName(), info.GetFileType()));
                }
            }
        }
        catch (GLib.GException)
        {
            // The Templates folder may be missing or unreadable.
        }

        var menu = Gio.Menu.New();
        foreach (var (file, name, type) in entries.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (type == Gio.FileType.Directory)
            {
                var submenu = Read(file);
                if (submenu.GetNItems() > 0)
                    menu.AppendSubmenu(name, submenu);
            }
            else
            {
                var item = Gio.MenuItem.New(name, null);
                item.SetActionAndTargetValue("win.new-from-template", GLib.Variant.NewString(file.GetUri()));
                menu.AppendItem(item);
            }
        }
        return menu;
    }
}
