namespace Atomic.Files;

internal static class OpenWithDialog
{
    public static Task<Gio.AppInfo?> Choose(Gtk.Widget parent, string fileName, Gio.AppInfo[] choices)
    {
        var completion = new TaskCompletionSource<Gio.AppInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.AlertDialog.New("Open With", $"Choose an application for “{fileName}”.");
        var list = Gtk.ListBox.New();
        list.AddCssClass("boxed-list");
        list.SelectionMode = Gtk.SelectionMode.Single;
        list.ActivateOnSingleClick = false;
        foreach (var app in choices)
        {
            var content = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
            Widgets.Margins(content, 12, 7);
            var icon = Gtk.Image.New();
            icon.PixelSize = 24;
            using var appIcon = app.GetIcon();
            Widgets.SetIcon(icon, appIcon, "application-x-executable-symbolic");
            content.Append(icon);
            content.Append(Widgets.EllipsizedLabel(app.GetDisplayName()));
            list.Append(content);
        }
        list.SelectRow(list.GetRowAtIndex(0));
        var scroll = Widgets.Scroll(list);
        scroll.MaxContentHeight = 310;
        scroll.PropagateNaturalHeight = true;
        dialog.ExtraChild = scroll;
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("open", "Open");
        dialog.CloseResponse = "cancel";
        dialog.DefaultResponse = "open";
        dialog.SetResponseAppearance("open", Adw.ResponseAppearance.Suggested);
        list.OnRowSelected += (_, _) => dialog.SetResponseEnabled("open", list.GetSelectedRow() is not null);
        list.OnRowActivated += (_, args) =>
        {
            completion.TrySetResult(choices[args.Row.GetIndex()]);
            dialog.Close();
        };
        dialog.OnResponse += (_, args) => completion.TrySetResult(
            args.Response == "open" && list.GetSelectedRow() is { } row ? choices[row.GetIndex()] : null);
        dialog.Present(parent);
        return completion.Task;
    }
}
