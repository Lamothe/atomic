using System.Net.Sockets;
using System.Text;
using Atomic.Desktop.Control;
using Atomic.Shared.WindowChrome;

namespace Atomic.Images;

internal sealed class ViewerWindow
{
    public const string AppName = "ATOMIC Images";
    private readonly Adw.ApplicationWindow window;
    private readonly Adw.WindowTitle title = Adw.WindowTitle.New(AppName, "");
    private readonly Adw.ToastOverlay toasts = Adw.ToastOverlay.New();
    private readonly Adw.StatusPage empty = Adw.StatusPage.New();
    private readonly Gtk.Stack content = Gtk.Stack.New();
    private readonly Gtk.Box tools = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
    private readonly Gtk.ToggleButton view = Gtk.ToggleButton.NewWithLabel("View");
    private readonly ImageCanvas canvas;
    private readonly Dictionary<string, Gio.SimpleAction> actions = [];
    private ImageDocument? image;
    private bool busy;
    private bool closing;

    public static void Configure(Adw.Application app)
    {
        app.SetAccelsForAction("win.open", ["<Control>o"]);
        app.SetAccelsForAction("win.copy", ["<Control>c"]);
        app.SetAccelsForAction("win.save", ["<Control>s", "<Control><Shift>s"]);
        app.SetAccelsForAction("win.undo", ["<Control>z"]);
        app.SetAccelsForAction("win.close", ["<Control>w"]);
        app.SetAccelsForAction("win.region", ["<Control><Shift>r"]);
        app.SetAccelsForAction("win.screen", ["<Control><Shift>f"]);
        using var css = Gtk.CssProvider.New();
        css.LoadFromString(".image-canvas { background-color: alpha(currentColor, 0.05); }");
        if (Gdk.Display.GetDefault() is { } display)
            Gtk.StyleContext.AddProviderForDisplay(display, css, 600);
    }

    public ViewerWindow(Adw.Application app)
    {
        window = Adw.ApplicationWindow.New(app);
        window.Title = AppName;
        window.SetDefaultSize(920, 650);
        canvas = new(Refresh);

        Action("open", () => Run(Open));
        Action("copy", () => Run(Copy));
        Action("save", () => Run(Save));
        Action("region", () => Run(() => Capture(region: true)));
        Action("screen", () => Run(() => Capture(region: false)));
        Action("undo", () => { image?.Undo(); canvas.Refresh(); Refresh(); });
        Action("close", window.Close);
        window.OnCloseRequest += (_, _) =>
        {
            if (!closing && (busy || image?.Dirty == true))
            {
                Run(async () =>
                {
                    if (await ConfirmDiscard())
                    {
                        closing = true;
                        window.Close();
                    }
                });
                return true;
            }
            SetImage(null);
            return false;
        };

        var header = Adw.HeaderBar.New();
        header.TitleWidget = title;
        if (GtkWindowChrome.DecorationLayout is { } layout)
            header.DecorationLayout = layout;
        header.PackStart(Button("Open", "win.open", "Open Image (Ctrl+O)"));
        var capture = Gtk.MenuButton.New();
        capture.Label = "Capture";
        var menu = Gio.Menu.New();
        menu.Append("Capture Region…", "win.region");
        menu.Append("Capture Screen", "win.screen");
        capture.SetMenuModel(menu);
        header.PackStart(capture);
        header.PackEnd(Button("Save PNG…", "win.save", "Save a flattened PNG copy (Ctrl+S)"));
        header.PackEnd(Button("Copy", "win.copy", "Copy the image with its edits (Ctrl+C)"));

        empty.Title = "Open an image or take a screenshot";
        empty.Description = "Use Capture to grab a region or the whole screen.";
        empty.IconName = "image-x-generic-symbolic";
        content.Vexpand = true;
        content.AddNamed(empty, "empty");
        content.AddNamed(canvas.Widget, "image");

        tools.AddCssClass("toolbar");
        var pens = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        pens.AddCssClass("linked");
        var highlight = Gtk.ToggleButton.NewWithLabel("Highlight");
        var redact = Gtk.ToggleButton.NewWithLabel("Redact");
        highlight.SetGroup(view);
        redact.SetGroup(view);
        view.SetActive(true);
        view.SetTooltipText("View without drawing");
        highlight.SetTooltipText("Draw with a translucent yellow pen");
        redact.SetTooltipText("Cover sensitive details with an opaque black pen");
        view.OnToggled += (_, _) => { if (view.Active) canvas.SetTool(Tool.View); };
        highlight.OnToggled += (_, _) => { if (highlight.Active) canvas.SetTool(Tool.Highlight); };
        redact.OnToggled += (_, _) => { if (redact.Active) canvas.SetTool(Tool.Redact); };
        pens.Append(view);
        pens.Append(highlight);
        pens.Append(redact);
        tools.Append(pens);
        var undo = Gtk.Button.NewFromIconName("edit-undo-symbolic");
        undo.SetActionName("win.undo");
        undo.SetTooltipText("Undo last mark (Ctrl+Z)");
        tools.Append(undo);
        var spacer = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        spacer.Hexpand = true;
        tools.Append(spacer);
        var zoom = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        zoom.AddCssClass("linked");
        var fit = Gtk.Button.NewWithLabel("Fit");
        fit.SetTooltipText("Fit the image to the window");
        fit.OnClicked += (_, _) => canvas.Fit();
        zoom.Append(fit);
        var actual = Gtk.Button.NewWithLabel("100%");
        actual.SetTooltipText("Show the image at original size");
        actual.OnClicked += (_, _) => canvas.ActualSize();
        zoom.Append(actual);
        tools.Append(zoom);

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        toolbar.AddBottomBar(tools);
        toolbar.Content = content;
        toasts.Child = toolbar;
        window.Content = toasts;
        Refresh();
    }

    public void Show(Gio.File? file = null)
    {
        window.Present();
        if (file is not null)
        {
            // The signal owns the Gio.File; do not keep it past this invocation.
            var path = file.GetPath();
            Run(() => Load(path));
        }
    }

    private static Gtk.Button Button(string label, string action, string hint)
    {
        var button = Gtk.Button.NewWithLabel(label);
        button.SetActionName(action);
        button.SetTooltipText(hint);
        return button;
    }

    private void Action(string name, Action invoke)
    {
        var action = Gio.SimpleAction.New(name, null);
        action.OnActivate += (_, _) => invoke();
        actions[name] = action;
        window.AddAction(action);
    }

    private async void Run(Func<Task> operation)
    {
        if (busy)
            return;
        busy = true;
        Refresh();
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            var dialog = Adw.AlertDialog.New("Could not complete the action", error.Message);
            dialog.AddResponse("ok", "OK");
            dialog.Present(window);
        }
        finally
        {
            busy = false;
            if (!closing)
                Refresh();
        }
    }

    private async Task Open()
    {
        if (!await ConfirmDiscard())
            return;
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Open Image";
        using var filter = Gtk.FileFilter.New();
        filter.SetName("Images");
        filter.AddPixbufFormats();
        using var filters = Gio.ListStore.New(Gtk.FileFilter.GetGType());
        filters.Append(filter);
        picker.SetFilters(filters);
        using var file = await Pick(() => picker.OpenAsync(window));
        if (file is not null)
            await Load(file.GetPath());
    }

    private async Task Load(string? path)
    {
        if (path is null)
            throw new IOException("Choose a local image file.");
        SetImage(await Task.Run(() => ImageDocument.Open(path)));
    }

    private async Task Copy()
    {
        if (image is not { } current)
            return;
        using var png = await current.ExportPng();
        using var provider = Gdk.ContentProvider.NewForBytes("image/png", png);
        using var clipboard = window.GetClipboard();
        if (!clipboard.SetContent(provider))
            throw new IOException("Could not copy the PNG to the clipboard.");
        toasts.AddToast(Adw.Toast.New("Image copied to clipboard"));
    }

    private async Task Save()
    {
        if (image is not { } current)
            return;
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Save PNG Copy";
        picker.InitialName = current.SourcePath is null ? $"{current.Name}.png" : $"{Path.GetFileNameWithoutExtension(current.Name)} - edited.png";
        using var file = await Pick(() => picker.SaveAsync(window));
        if (file is null)
            return;
        var path = file.GetPath() ?? throw new IOException("Choose a local destination for the PNG.");
        var png = Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase);
        if (!png)
            path += ".png";
        // The chooser could not confirm overwriting the appended filename.
        await current.SavePng(path, overwrite: png);
        toasts.AddToast(Adw.Toast.New($"Saved {Path.GetFileName(path)}"));
    }

    private static async Task<Gio.File?> Pick(Func<Task<Gio.File?>> choose)
    {
        try { return await choose(); }
        catch (GLib.GException error)
        {
            // GirCore does not expose the dialog error code. The chooser may be dismissed.
            error.Dispose();
            return null;
        }
    }

    private async Task Capture(bool region)
    {
        if (!await ConfirmDiscard())
            return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")) || !File.Exists(ControlClient.DefaultSocketPath))
            throw new IOException("Screenshot capture needs a running ATOMIC Desktop session.");

        window.Hide();
        try
        {
            // Let the compositor remove this window before freezing the desktop.
            window.GetDisplay().Sync();
            var png = await Task.Run(() =>
            {
                using var client = new ControlClient(ControlClient.DefaultSocketPath, receiveTimeout: region ? 125_000 : 15_000);
                var (ok, bytes) = client.Send(region ? "screenshot region" : "screenshot screen");
                if (ok)
                    return bytes;
                var message = Encoding.UTF8.GetString(bytes);
                throw new IOException(message.StartsWith("unknown command:", StringComparison.Ordinal)
                    ? "Update ATOMIC Desktop and sign out and back in to enable screenshot capture."
                    : message);
            });
            if (png.Length != 0)
                SetImage(await Task.Run(() => ImageDocument.FromCapture(png)));
        }
        catch (SocketException error)
        {
            throw new IOException("Could not reach ATOMIC Desktop to capture the screen.", error);
        }
        finally
        {
            window.Present();
        }
    }

    private Task<bool> ConfirmDiscard()
    {
        if (image?.Dirty != true)
            return Task.FromResult(true);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = Adw.AlertDialog.New("Discard unsaved changes?", "Save a PNG copy first if you want to keep this screenshot or your edits.");
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("discard", "Discard");
        dialog.DefaultResponse = dialog.CloseResponse = "cancel";
        dialog.SetResponseAppearance("discard", Adw.ResponseAppearance.Destructive);
        dialog.OnResponse += (_, response) => answer.TrySetResult(response.Response == "discard");
        dialog.Present(window);
        return answer.Task;
    }

    private void SetImage(ImageDocument? replacement)
    {
        var previous = image;
        image = replacement;
        canvas.SetImage(replacement);
        previous?.Dispose();
        view.SetActive(true);
        Refresh();
    }

    private void Refresh()
    {
        title.Title = image?.Name ?? AppName;
        title.Subtitle = image is { } current ? $"{current.Width} × {current.Height}{(current.Dirty ? "  ·  Unsaved" : "")}" : "";
        window.Title = image is { } item ? $"{item.Name} — {AppName}" : AppName;
        content.SetVisibleChildName(image is null ? "empty" : "image");
        canvas.Widget.Sensitive = !busy;
        tools.Visible = image is not null;
        tools.Sensitive = !busy;
        foreach (var (name, action) in actions)
            action.SetEnabled(!busy && (name switch
            {
                "copy" or "save" => image is not null,
                "undo" => image?.CanUndo == true,
                _ => true,
            }));
    }
}
