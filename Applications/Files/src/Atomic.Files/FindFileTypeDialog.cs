using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FindFileTypeDialog
{
    private static readonly Lazy<Dictionary<string, Choice>> RegisteredTypes = new(LoadTypes);

    public static void Show(Gtk.Widget parent, Action<SearchFileType, string?> apply)
    {
        var dialog = Adw.Dialog.New();
        dialog.Title = "Add File Type Filter";
        dialog.ContentWidth = 410;
        dialog.ContentHeight = 560;

        var cancel = Gtk.Button.NewWithMnemonic("_Cancel");
        var add = Gtk.Button.NewWithMnemonic("_Add");
        add.AddCssClass("suggested-action");
        add.Sensitive = false;
        dialog.DefaultWidget = add;

        var header = Adw.HeaderBar.New();
        header.ShowStartTitleButtons = header.ShowEndTitleButtons = false;
        header.PackStart(cancel);
        header.PackEnd(add);
        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        var search = Gtk.SearchEntry.New();
        search.PlaceholderText = "Search for file types";
        search.ActivatesDefault = true;
        Widgets.Margins(search, 8, 4);
        toolbar.AddTopBar(search);
        dialog.Child = toolbar;

        var keys = Gtk.StringList.New([]);
        var selection = Gtk.SingleSelection.New(keys);
        selection.Autoselect = false;
        selection.CanUnselect = true;
        var results = Gtk.ListView.New(selection, Widgets.Factory(CreateRow, BindRow));
        results.ShowSeparators = true;
        var state = Adw.StatusPage.New();
        state.IconName = "edit-find-symbolic";
        state.Title = "Search File Types";
        state.Description = "Search by type, name, or description";
        var stack = Gtk.Stack.New();
        stack.AddNamed(state, "status");
        stack.AddNamed(Widgets.Scroll(results), "results");
        stack.VisibleChildName = "status";
        toolbar.Content = stack;

        search.OnSearchChanged += (_, _) =>
        {
            var query = search.GetText().Trim();
            var matches = query.Length > 0 ? Find(query) : [];
            selection.Selected = uint.MaxValue;
            keys.Splice(0, keys.GetNItems(), matches);
            if (matches.Length > 0)
            {
                stack.VisibleChildName = "results";
                return;
            }
            state.Title = query.Length == 0 ? "Search File Types" : "No File Types Found";
            state.Description = query.Length == 0 ? "Search by type, name, or description" : null;
            stack.VisibleChildName = "status";
        };
        selection.OnSelectionChanged += (_, _) => add.Sensitive = selection.GetSelectedItem() is not null;
        cancel.OnClicked += (_, _) => dialog.Close();
        add.OnClicked += (_, _) => AddSelection();
        results.OnActivate += (_, args) =>
        {
            selection.Selected = args.Position;
            AddSelection();
        };

        dialog.Present(parent);
        search.GrabFocus();

        void AddSelection()
        {
            if (selection.GetSelectedItem() is not Gtk.StringObject item ||
                !RegisteredTypes.Value.TryGetValue(item.GetString(), out var choice))
                return;
            dialog.Close();
            apply(choice.Category, choice.Category == SearchFileType.Custom ? choice.Key : null);
        }
    }

    private static string[] Find(string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var extension = query.TrimStart('.');
        var byExtension = extension.Length > 0 && extension.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            ? Gio.Functions.ContentTypeGuess($"file.{extension}", [], out _) : null;
        if (byExtension == "application/octet-stream")
            byExtension = null;

        return RegisteredTypes.Value.Values
            .Where(choice => choice.Key == byExtension || words.All(word =>
                choice.Key.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                choice.Description.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
            .OrderByDescending(choice => choice.Key.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(choice => choice.Key == byExtension)
            .ThenBy(choice => choice.Description, StringComparer.CurrentCultureIgnoreCase)
            .Select(choice => choice.Key)
            .ToArray();
    }

    private static Gtk.Widget CreateRow(Gtk.ListItem _)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        Widgets.Margins(row, 14, 9);
        var icon = Gtk.Image.New();
        icon.PixelSize = 32;
        row.Append(icon);
        var text = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        text.Hexpand = true;
        var detail = Widgets.EllipsizedLabel();
        detail.AddCssClass("caption");
        detail.AddCssClass("dim-label");
        text.Append(Widgets.EllipsizedLabel());
        text.Append(detail);
        row.Append(text);
        return row;
    }

    private static void BindRow(Gtk.ListItem item, Gtk.Widget row)
    {
        if (item.Item is not Gtk.StringObject key || !RegisteredTypes.Value.TryGetValue(key.GetString(), out var choice) ||
            row.GetFirstChild() is not Gtk.Image icon || row.GetLastChild() is not Gtk.Box text ||
            text.GetFirstChild() is not Gtk.Label title || text.GetLastChild() is not Gtk.Label detail)
            return;
        title.SetText(choice.Description);
        detail.SetText(choice.Category == SearchFileType.Custom ? choice.Key : "File type group");
        using var themed = Gio.Functions.ContentTypeGetSymbolicIcon(choice.IconType);
        Widgets.SetIcon(icon, themed, "text-x-generic-symbolic");
    }

    private static Dictionary<string, Choice> LoadTypes()
    {
        var types = new Dictionary<string, Choice>(StringComparer.Ordinal);
        var registered = Gio.Functions.ContentTypesGetRegistered();
        try
        {
            GLib.List.Foreach(registered, pointer =>
            {
                if (Marshal.PtrToStringUTF8(pointer) is { Length: > 0 } type)
                    types.TryAdd(type, new Choice(type, Gio.Functions.ContentTypeGetDescription(type), type));
            });
        }
        finally
        {
            GLib.List.Foreach(registered, FreeString);
            registered.Handle.Dispose();
        }
        types.Add("archives", new Choice("archives", "Archives", "application/zip", SearchFileType.Archives));
        types.Add("presentations", new Choice("presentations", "Presentations", "application/vnd.oasis.opendocument.presentation",
            SearchFileType.Presentations));
        return types;
    }

    private sealed record Choice(string Key, string Description, string IconType, SearchFileType Category = SearchFileType.Custom);

    [DllImport("libglib-2.0.so.0", EntryPoint = "g_free")]
    private static extern void FreeString(nint value);
}
