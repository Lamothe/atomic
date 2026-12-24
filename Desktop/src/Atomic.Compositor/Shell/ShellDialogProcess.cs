namespace Atomic.Desktop.Compositor;

// A separate process gives the GTK loop its own thread and Wayland connection.
internal static class ShellDialogProcess
{
    internal static int Run(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable("GTK_THEME", null);
            GLib.Module.Initialize();
            GLib.Functions.SetPrgname(ShellDialog.AppId);
            Adw.Module.Initialize();
            Adw.StyleManager.GetDefault().ColorScheme = Adw.ColorScheme.ForceDark;
            switch (args)
            {
                case ["--section-name", var limit, .. var rest] when rest.Length <= 1 && int.TryParse(limit, out var length) && length > 0:
                    var rename = rest.Length == 1;
                    var name = Show(rename ? "Rename App Section" : "New App Section",
                        rename ? "Enter a new name for this section." : "Name the section for this app.",
                        confirm: rename ? "_Rename" : "_Create", entryLength: length, initial: rest.FirstOrDefault() ?? "");
                    if (name is null) return 2;
                    Console.WriteLine(name);
                    return 0;
                case ["--uninstall", var path, var app]:
                    return ShellUninstall.Run(path, app);
                case [var heading, var body, var confirm]:
                    return Show(heading, body, confirm: confirm) is null ? 1 : 0;
                default:
                    return 2;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"atomic-dialog: {error.Message}");
            return 1;
        }
    }

    internal static string? Show(string heading, string body, string[]? details = null,
        string? confirm = null, int? entryLength = null, string initial = "")
    {
        var dialog = Adw.AlertDialog.New(heading, body);
        dialog.ContentWidth = 420;
        dialog.AddResponse("close", confirm is null ? "_Close" : "_Cancel");
        dialog.CloseResponse = dialog.DefaultResponse = "close";
        Gtk.Entry? entry = null;
        if (entryLength is int length)
        {
            entry = Gtk.Entry.New();
            entry.PlaceholderText = "Section name";
            entry.MaxLength = length;
            entry.SetText(initial);
            entry.ActivatesDefault = true;
            dialog.ExtraChild = entry;
        }
        else if (details is { Length: > 0 })
        {
            var rows = Gtk.ListBox.New();
            rows.SelectionMode = Gtk.SelectionMode.None;
            rows.AddCssClass("boxed-list");
            foreach (var detail in details)
            {
                var label = Gtk.Label.New(detail);
                label.Xalign = 0;
                label.Wrap = true;
                label.WrapMode = Pango.WrapMode.WordChar;
                label.Selectable = true;
                label.MarginTop = label.MarginBottom = 10;
                label.MarginStart = label.MarginEnd = 14;
                if (confirm is not null) label.AddCssClass("monospace");
                var row = Gtk.ListBoxRow.New();
                row.Activatable = row.Selectable = false;
                row.Child = label;
                rows.Append(row);
            }
            var scroll = Gtk.ScrolledWindow.New();
            scroll.HscrollbarPolicy = Gtk.PolicyType.Never;
            scroll.PropagateNaturalHeight = true;
            scroll.MaxContentHeight = 192;
            scroll.Child = rows;
            dialog.ExtraChild = scroll;
        }
        if (confirm is not null)
        {
            dialog.AddResponse("confirm", confirm);
            dialog.SetResponseAppearance("confirm", entry is null ? Adw.ResponseAppearance.Destructive : Adw.ResponseAppearance.Suggested);
            if (entry is not null)
            {
                dialog.DefaultResponse = "confirm";
                void Changed() => dialog.SetResponseEnabled("confirm", !string.IsNullOrWhiteSpace(entry.GetText()));
                Changed();
                entry.OnChanged += (_, _) => Changed();
            }
        }
        var loop = GLib.MainLoop.New(null, false);
        string? result = null;
        var responded = false;
        dialog.OnResponse += (_, args) =>
        {
            result = args.Response == "confirm" ? (entry?.GetText().Trim() ?? "") : null;
            responded = true;
            loop.Quit();
        };
        dialog.Present(null);
        entry?.GrabFocus();
        entry?.SelectRegion(0, -1);
        if (!responded) loop.Run();
        return result;
    }
}
