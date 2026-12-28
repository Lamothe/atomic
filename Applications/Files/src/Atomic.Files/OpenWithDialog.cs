using Atomic.Shared.WindowChrome;

namespace Atomic.Files;

internal static class OpenWithDialog
{
    internal sealed record Choice(Gio.AppInfo App, bool SetAsDefault, string? LauncherPath = null);

    public static Task<Choice?> Choose(Gtk.Window parent, Gio.File target, string fileName, Gio.AppInfo[] choices, Gio.AppInfo? defaultApp)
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

        var pickerError = Widgets.EllipsizedLabel("");
        pickerError.AddCssClass("error");
        pickerError.Wrap = true;
        pickerError.Ellipsize = Pango.EllipsizeMode.None;
        pickerError.Visible = false;
        content.Append(pickerError);

        var chooseAnother = Gtk.Button.NewWithLabel("Choose Another Application…");
        chooseAnother.TooltipText = "Open this file with a program of your choice that is not listed above (it will be remembered, but will not become the default)";
        chooseAnother.Halign = Gtk.Align.Start;
        content.Append(chooseAnother);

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
        chooseAnother.OnClicked += async (_, _) =>
        {
            chooseAnother.Sensitive = false;
            pickerError.Visible = false;
            try
            {
                var picker = Gtk.FileDialog.New();
                picker.Title = "Choose an Application";
                picker.Modal = true;
                picker.AcceptLabel = "Select";
                var filter = Gtk.FileFilter.New();
                filter.SetName("Applications and executables");
                filter.AddMimeType("application/x-executable");
                filter.AddMimeType("application/vnd.appimage");
                filter.AddMimeType("application/x-desktop");
                filter.AddMimeType("text/x-shellscript");
                picker.SetDefaultFilter(filter);
                if (Directory.Exists("/usr/share/applications"))
                    picker.SetInitialFolder(Gio.FileHelper.NewForPath("/usr/share/applications"));
                using var picked = await PickProgram(picker, dialog);
                if (picked is null)
                    return;
                var app = FileApps.CreateCustomLauncher(picked, target);
                if (!completion.TrySetResult(new Choice(app, SetAsDefault: false, LauncherPath: picked.GetPath())))
                    app.Dispose();
                dialog.Close();
            }
            catch (Exception error)
            {
                pickerError.SetText(error.Message);
                pickerError.Visible = true;
            }
            finally
            {
                chooseAnother.Sensitive = true;
            }
        };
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

        if (choices.Length == 0)
        {
            open.Sensitive = false;
            setDefault.Sensitive = false;
        }
        list.SelectRow(list.GetRowAtIndex(0));
        dialog.DefaultWidget = open;
        dialog.Present();
        list.GetSelectedRow()?.GrabFocus();
        return completion.Task;
    }

    private static async Task<Gio.File?> PickProgram(Gtk.FileDialog picker, Gtk.Window parent)
    {
        try { return await picker.OpenAsync(parent); }
        catch (GLib.GException) { return null; } // The user dismissed the picker.
    }

    private static Gtk.Overlay WithResizeGrip(Gtk.Window dialog, Gtk.Widget content)
    {
        var overlay = Gtk.Overlay.New();
        overlay.Child = content;
        var grip = Gtk.Image.NewFromIconName("list-drag-handle-symbolic");
        grip.Halign = grip.Valign = Gtk.Align.End;
        grip.CanTarget = true;
        grip.TooltipText = "Drag to resize";
        grip.AddCssClass("dim-label");
        grip.SetCursorFromName("se-resize");
        overlay.AddOverlay(grip);

        var press = Gtk.GestureClick.New();
        press.Button = 1;
        press.OnPressed += (_, _) =>
        {
            var input = press.GetCurrentEvent();
            if (dialog.GetSurface() is not { } surface || press.GetCurrentEventDevice() is not { } device ||
                input is null || !input.GetPosition(out var x, out var y))
                return;

            Gdk.Internal.Toplevel.BeginResize(surface.Handle.DangerousGetHandle(), Gdk.SurfaceEdge.SouthEast,
                device.Handle.DangerousGetHandle(), (int)press.GetCurrentButton(), x, y, input.GetTime());
        };
        grip.AddController(press);
        return overlay;
    }
}
