using Atomic.Drive;
using Atomic.Shared.WindowChrome;

namespace Atomic.Files;

internal sealed class GoogleDriveWindow
{
    private static GoogleDriveWindow? active;
    private readonly Adw.Window window = Adw.Window.New();
    private readonly Gtk.ListBox list = Gtk.ListBox.New();
    private readonly Gtk.Label status = Gtk.Label.New("");
    private readonly Gtk.Label location = Gtk.Label.New("");
    private readonly DesktopDriveClient drive = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<GoogleDriveEntry> folders = [new("root", "My Drive", GoogleDriveEntry.FolderType)];
    private GoogleDriveEntry[] entries = [];
    private readonly Gtk.Button account;
    private readonly Gtk.Button up;
    private readonly Gtk.Button reload;
    private readonly Gtk.Button create;
    private readonly Gtk.Button probe;
    private readonly Gtk.Button upload;
    private readonly Gtk.Button download;
    private readonly Gtk.Button replace;
    private bool connected;
    private bool busy;
    private bool closed;

    private GoogleDriveWindow(Adw.Application app, Gtk.Window? parent)
    {
        window.Application = app;
        window.Title = "Google Drive — ATOMIC Desktop";
        window.TransientFor = parent;
        window.DestroyWithParent = true;
        window.SetDefaultSize(640, 500);
        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        if (GtkWindowChrome.DecorationLayout is { } decoration)
            header.DecorationLayout = decoration;
        toolbar.AddTopBar(header);
        window.Content = toolbar;

        account = Button("Connect…", ChangeAccountAsync);
        header.PackStart(account);
        probe = Button("Test Connection…", ProbeAsync);
        header.PackEnd(probe);
        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        Widgets.Margins(body, 14, 14);
        toolbar.Content = body;

        var controls = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        up = Widgets.IconButton("go-up-symbolic", "Parent folder", () => _ = RunAsync(GoUpAsync));
        reload = Widgets.IconButton("view-refresh-symbolic", "Reload folder", () => _ = RunAsync(RefreshAsync));
        create = Button("New Folder…", CreateFolderAsync);
        upload = Button("Upload…", () => UploadAsync(null));
        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        actions.Halign = Gtk.Align.End;
        download = Button("Download…", DownloadAsync);
        replace = Button("Replace…", () => UploadAsync(Selected));
        location.Halign = Gtk.Align.Start;
        location.Hexpand = true;
        location.Ellipsize = Pango.EllipsizeMode.Middle;
        location.AddCssClass("heading");
        foreach (var widget in new Gtk.Widget[] { up, reload, location, create, upload })
            controls.Append(widget);
        body.Append(controls);

        list.AddCssClass("boxed-list");
        list.SelectionMode = Gtk.SelectionMode.Single;
        list.ActivateOnSingleClick = false;
        list.OnRowSelected += (_, _) => UpdateControls();
        list.OnRowActivated += (sender, args) =>
        {
            if (EntryAt(args.Row.GetIndex()) is { IsFolder: true } folder)
                _ = RunAsync(() => OpenFolderAsync(folder));
        };
        var scroll = Widgets.Scroll(list);
        scroll.Vexpand = true;
        body.Append(scroll);
        status.Wrap = true;
        status.Selectable = true;
        status.Xalign = 0;
        body.Append(status);
        actions.Append(download);
        actions.Append(replace);
        body.Append(actions);

        window.OnCloseRequest += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            if (!busy)
                DisposeConnection();
            if (ReferenceEquals(active, this))
                active = null;
            return false;
        };
        UpdateControls();
    }

    public static void Show(Adw.Application app, Gtk.Window? parent = null)
    {
        if (active is { } existing)
        {
            existing.window.Present();
            return;
        }
        var view = new GoogleDriveWindow(app, parent);
        active = view;
        view.window.Present();
        _ = view.RunAsync(async () =>
        {
            view.connected = await view.drive.IsConnectedAsync(view.lifetime.Token);
            if (view.connected)
                await view.RefreshAsync();
            else
                view.SetStatus("Connect using a Desktop OAuth client from Google Cloud. Only files authorised for this app will appear.");
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closed)
            return;
        busy = true;
        SetStatus("Working…");
        UpdateControls();
        try { await action(); }
        catch (OperationCanceledException)
        {
            if (!closed)
                SetStatus("The operation timed out or was cancelled.");
        }
        catch (Exception error) when (error is GoogleDriveException or IOException or UnauthorizedAccessException or
            HttpRequestException or System.Text.Json.JsonException or GLib.GException)
        {
            var message = error is GoogleDriveException or IOException or UnauthorizedAccessException ? error.Message
                : error is HttpRequestException ? "Could not reach Google Drive. Check your connection and try again."
                : "Google Drive could not complete the operation. Check the client configuration and try again.";
            SetStatus(message);
            if (error is GLib.GException glib)
                glib.Dispose();
        }
        finally
        {
            busy = false;
            if (closed)
                DisposeConnection();
            else
                UpdateControls();
        }
    }

    private async Task ChangeAccountAsync()
    {
        if (connected)
        {
            await drive.DisconnectAsync(lifetime.Token);
            connected = false;
            folders.RemoveRange(1, folders.Count - 1);
            ShowEntries([]);
            SetStatus("Disconnected on this device.");
            return;
        }
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Choose Google Desktop OAuth Client JSON";
        using var file = await PickAsync(() => picker.OpenAsync(window));
        if (file is null)
            return;
        var path = file.GetPath() ?? throw new GoogleDriveException("Choose a local client JSON file.");
        await drive.ConnectAsync(path, async uri =>
        {
            SetStatus("Finish signing in in your web browser. Close this window to cancel.");
            using var target = Gio.FileHelper.NewForUri(uri.AbsoluteUri);
            using var launch = window.GetDisplay().GetAppLaunchContext();
            if (!await FileApps.LaunchDefault(target, launch))
                throw new GoogleDriveException("Could not open the default web browser for Google sign-in.");
        }, lifetime.Token);
        connected = true;
        await RefreshAsync();
    }

    private async Task ProbeAsync()
    {
        if (!await ConfirmAsync(Adw.AlertDialog.New("Test Google Drive Connection?",
            "ATOMIC Desktop will upload one dummy file, download it to verify the contents and move it to Trash."), "Run Test"))
            return;
        SetStatus("Testing upload and download…");
        await drive.ProbeAsync(lifetime.Token);
        SetStatus("Connection test passed. The test file is in Trash.");
    }

    private void DisposeConnection()
    {
        drive.Dispose();
        lifetime.Dispose();
    }

    private async Task OpenFolderAsync(GoogleDriveEntry folder)
    {
        var children = await drive.ListAsync(folder.Id, lifetime.Token);
        folders.Add(folder);
        ShowEntries(children);
    }

    private async Task GoUpAsync()
    {
        if (folders.Count <= 1)
            return;
        var children = await drive.ListAsync(folders[^2].Id, lifetime.Token);
        folders.RemoveAt(folders.Count - 1);
        ShowEntries(children);
    }

    private async Task RefreshAsync() => ShowEntries(await drive.ListAsync(folders[^1].Id, lifetime.Token));

    private async Task CreateFolderAsync()
    {
        var input = Gtk.Entry.New();
        input.PlaceholderText = "Folder name";
        input.ActivatesDefault = true;
        var asked = Adw.AlertDialog.New("New Google Drive Folder", null);
        asked.ExtraChild = input;
        if (!await ConfirmAsync(asked, "Create"))
            return;
        var name = input.GetText().Trim();
        if (name.Length == 0)
            throw new GoogleDriveException("Enter a folder name.");
        await drive.CreateFolderAsync(folders[^1].Id, name, lifetime.Token);
        await RefreshAsync();
    }

    private async Task UploadAsync(GoogleDriveEntry? target)
    {
        if (target is not null && !await ConfirmAsync(Adw.AlertDialog.New("Replace Google Drive File?",
            $"This replaces the contents of “{target.Name}”."), "Replace"))
            return;
        using var picker = Gtk.FileDialog.New();
        picker.Title = target is null ? "Choose a File to Upload" : "Choose the Replacement File";
        using var file = await PickAsync(() => picker.OpenAsync(window));
        if (file is null)
            return;
        var path = file.GetPath() ?? throw new GoogleDriveException("Choose a local file to upload.");
        SetStatus("Uploading…");
        await drive.UploadAsync(folders[^1].Id, path, target?.Id, lifetime.Token);
        await RefreshAsync();
        SetStatus(target is null ? "Upload complete." : "File replaced.");
    }

    private async Task DownloadAsync()
    {
        if (Selected is not { IsBinary: true } file)
            return;
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Download Google Drive File";
        var name = string.Concat(file.Name.Select(c => c == '/' || char.IsControl(c) ? '_' : c)).Trim();
        picker.InitialName = name.Length == 0 || name is "." or ".." ? "Download" : name;
        using var destination = await PickAsync(() => picker.SaveAsync(window));
        if (destination is null)
            return;
        var path = destination.GetPath() ?? throw new GoogleDriveException("Choose a local download destination.");
        SetStatus("Downloading…");
        await drive.DownloadAsync(file.Id, path, lifetime.Token);
        SetStatus("Download complete.");
    }

    private async Task<bool> ConfirmAsync(Adw.AlertDialog dialog, string action)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("accept", action);
        dialog.CloseResponse = "cancel";
        dialog.SetResponseAppearance("accept", Adw.ResponseAppearance.Suggested);
        dialog.DefaultResponse = "accept";
        dialog.OnResponse += (_, args) => result.TrySetResult(args.Response == "accept");
        dialog.Present(window);
        return await result.Task.WaitAsync(lifetime.Token);
    }

    private async Task<Gio.File?> PickAsync(Func<Task<Gio.File?>> pick)
    {
        SetStatus("");
        try { return await pick(); }
        catch (GLib.GException error)
        {
            error.Dispose();
            return null;
        }
    }

    private void ShowEntries(GoogleDriveEntry[] values)
    {
        if (closed)
            return;
        list.RemoveAll();
        entries = values;
        foreach (var entry in values)
        {
            var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
            Widgets.Margins(row, 9, 8);
            var icon = Gtk.Image.NewFromIconName(entry.IsFolder ? "folder-symbolic" : "text-x-generic-symbolic");
            row.Append(icon);
            var label = Widgets.EllipsizedLabel(entry.Name);
            label.TooltipText = entry.Name;
            row.Append(label);
            list.Append(row);
        }
        SetStatus(values.Length == 0 ? "No files ATOMIC can access in this folder." : $"{values.Length:N0} items");
        UpdateControls();
    }

    private GoogleDriveEntry? Selected => list.GetSelectedRow() is { } row ? EntryAt(row.GetIndex()) : null;
    private GoogleDriveEntry? EntryAt(int index) => index >= 0 && index < entries.Length ? entries[index] : null;

    private Gtk.Button Button(string label, Func<Task> action)
    {
        var button = Gtk.Button.NewWithLabel(label);
        button.OnClicked += (_, _) => _ = RunAsync(action);
        return button;
    }

    private void SetStatus(string text)
    {
        if (!closed)
            status.SetText(text);
    }

    private void UpdateControls()
    {
        if (closed)
            return;
        account.Label = connected ? "Disconnect" : "Connect…";
        account.Sensitive = !busy;
        probe.Sensitive = connected && !busy;
        location.SetText(connected ? string.Join(" / ", folders.Select(folder => folder.Name)) : "Google Drive");
        up.Sensitive = connected && !busy && folders.Count > 1;
        list.Sensitive = reload.Sensitive = create.Sensitive = upload.Sensitive = connected && !busy;
        download.Sensitive = replace.Sensitive = connected && !busy && Selected is { IsBinary: true };
    }
}
