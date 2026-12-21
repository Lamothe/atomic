using Atomic.Shared.WindowChrome;

namespace Atomic.Files;

internal static class OpenWithDialog
{
    internal sealed record Choice(Gio.AppInfo App, bool SetAsDefault);

    public static Task<Choice?> Choose(Gtk.Window parent, string fileName, Gio.AppInfo[] choices, Gio.AppInfo? defaultApp)
    {
        var completion = new TaskCompletionSource<Choice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.Window.New();
        dialog.Title = "Open With";
        dialog.TransientFor = parent;
        dialog.Modal = true;
        dialog.DestroyWithParent = true;
        dialog.Resizable = true;
        dialog.SetDefaultSize(480, 400);

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        var layout = GtkWindowChrome.DecorationLayout;
        if (layout is not null)
            header.DecorationLayout = layout;
        toolbar.AddTopBar(header);
        dialog.Content = toolbar;

        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        Widgets.Margins(content, 16, 12);
        toolbar.Content = layout is null ? content : WithResizeGrip(dialog, content);
        var prompt = Widgets.EllipsizedLabel($"Choose an application for “{fileName}”.");
        prompt.TooltipText = fileName;
        content.Append(prompt);

        var list = Gtk.ListBox.New();
        list.AddCssClass("boxed-list");
        list.SelectionMode = Gtk.SelectionMode.Single;
        list.ActivateOnSingleClick = false;
        foreach (var app in choices)
        {
            var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
            Widgets.Margins(row, 12, 7);
            var icon = Gtk.Image.New();
            icon.PixelSize = 24;
            using var appIcon = app.GetIcon();
            Widgets.SetIcon(icon, appIcon, "application-x-executable-symbolic");
            row.Append(icon);
            var name = Widgets.EllipsizedLabel(app.GetDisplayName());
            name.Hexpand = true;
            row.Append(name);
            if (ReferenceEquals(app, defaultApp))
            {
                var current = Gtk.Label.New("Default");
                current.AddCssClass("dim-label");
                row.Append(current);
            }
            list.Append(row);
        }
        content.Append(Widgets.Scroll(list));

        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var setDefault = Gtk.Button.NewWithLabel("Set as Default");
        setDefault.TooltipText = "Use the selected application by default for this file type";
        var cancel = Gtk.Button.NewWithLabel("Cancel");
        var open = Gtk.Button.NewWithLabel("Open");
        open.AddCssClass("suggested-action");
        var spacer = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        spacer.Hexpand = true;
        actions.Append(setDefault);
        actions.Append(spacer);
        actions.Append(cancel);
        actions.Append(open);
        content.Append(actions);

        void Finish(Gtk.ListBoxRow? row, bool makeDefault)
        {
            if (row is null)
                return;
            completion.TrySetResult(new Choice(choices[row.GetIndex()], makeDefault));
            dialog.Close();
        }

        list.OnRowSelected += (_, args) =>
        {
            open.Sensitive = args.Row is not null;
            setDefault.Sensitive = args.Row is { } row && !ReferenceEquals(choices[row.GetIndex()], defaultApp);
        };
        list.OnRowActivated += (_, args) => Finish(args.Row, makeDefault: false);
        open.OnClicked += (_, _) => Finish(list.GetSelectedRow(), makeDefault: false);
        setDefault.OnClicked += (_, _) => Finish(list.GetSelectedRow(), makeDefault: true);
        cancel.OnClicked += (_, _) => dialog.Close();
        dialog.OnCloseRequest += (_, _) =>
        {
            completion.TrySetResult(null);
            return false;
        };
        dialog.OnDestroy += (_, _) => completion.TrySetResult(null);
        var escape = Gdk.Functions.KeyvalFromName("Escape");
        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != escape)
                return false;
            dialog.Close();
            return true;
        };
        dialog.AddController(keys);

        list.SelectRow(list.GetRowAtIndex(0));
        dialog.DefaultWidget = open;
        dialog.Present();
        list.GetSelectedRow()?.GrabFocus();
        return completion.Task;
    }

    private static Gtk.Overlay WithResizeGrip(Gtk.Window dialog, Gtk.Widget content)
    {
        // ATOMIC centers transient windows at the size requested by their client.
        // It does not act on interactive xdg_toplevel resize requests.
        var overlay = Gtk.Overlay.New();
        overlay.Child = content;
        var grip = Gtk.Image.NewFromIconName("list-drag-handle-symbolic");
        grip.Halign = grip.Valign = Gtk.Align.End;
        grip.CanTarget = true;
        grip.TooltipText = "Drag to resize";
        grip.AddCssClass("dim-label");
        grip.SetCursorFromName("se-resize");
        overlay.AddOverlay(grip);

        var drag = Gtk.GestureDrag.New();
        drag.OnDragEnd += (_, args) =>
        {
            if (dialog.GetSurface() is not { } surface)
                return;

            var display = dialog.GetDisplay();
            var monitor = display.GetMonitorAtSurface(surface) ?? display.GetMonitors().GetObject(0) as Gdk.Monitor;
            if (monitor is null)
                return;
            dialog.GetDefaultSize(out var width, out var height);
            monitor.GetGeometry(out var area);
            dialog.SetDefaultSize(Math.Clamp(width + (int)args.OffsetX, 320, Math.Max(320, area.Width - 48)),
                Math.Clamp(height + (int)args.OffsetY, 220, Math.Max(220, area.Height - 80)));
        };
        grip.AddController(drag);
        return overlay;
    }
}
