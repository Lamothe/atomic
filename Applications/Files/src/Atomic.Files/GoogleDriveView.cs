using Atomic.Drive;

namespace Atomic.Files;

internal sealed class GoogleDriveView : IDisposable
{
    private static event Action<GoogleDriveView>? AccountChanged;
    private readonly Adw.ApplicationWindow window;
    private readonly Gtk.Box body = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
    private readonly DriveFolderLocation? folder;
    private readonly Action<DriveFolderLocation?> browse;
    private readonly Gtk.ListBox list = Gtk.ListBox.New();
    private readonly Gtk.Label status = Gtk.Label.New("");
    private readonly DesktopDriveClient drive = new();
    private readonly CancellationTokenSource lifetime = new();
    private GoogleDriveEntry[] entries = [];
    private readonly Gtk.Button account;
    private readonly Gtk.Button create;
    private readonly Gtk.Button probe;
    private readonly Gtk.Button upload;
    private readonly Gtk.Button download;
    private readonly Gtk.Button replace;
    private bool connected;
    private bool busy;
    private bool closed;
    private bool accountChanged;

    public GoogleDriveView(Adw.ApplicationWindow window, DriveFolderLocation? folder, Action<DriveFolderLocation?> browse)
    {
        this.window = window;
        this.folder = folder;
        this.browse = browse;
        Widgets.Margins(body, 14, 14);

        var connection = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        account = Button("Connect…", ChangeAccountAsync);
        probe = Button("Test Connection…", ProbeAsync);
        connection.Append(account);
        connection.Append(probe);
        body.Append(connection);

        var controls = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        create = Button("New Folder…", CreateFolderAsync);
        upload = Button("Upload…", () => UploadAsync(null));
        controls.Append(create);
        controls.Append(upload);
        body.Append(controls);

        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        actions.Halign = Gtk.Align.End;
        download = Button("Download…", DownloadAsync);
        replace = Button("Replace…", () => UploadAsync(Selected));
        list.AddCssClass("boxed-list");
        list.SelectionMode = Gtk.SelectionMode.Single;
        list.ActivateOnSingleClick = false;
        list.OnRowSelected += (_, _) => UpdateControls();
        list.OnRowActivated += (_, args) =>
        {
            if (!busy && connected && EntryAt(args.Row.GetIndex()) is { IsFolder: true } child)
                browse(new DriveFolderLocation(child.Id, child.Name, folder));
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

        AccountChanged += OnAccountChanged;
        UpdateControls();
    }

    public Gtk.Widget Widget => body;
    private string FolderId => folder?.Id ?? "root";

    public void Refresh() => _ = RunAsync(LoadAsync);

    private async Task LoadAsync()
    {
        connected = await drive.IsConnectedAsync(lifetime.Token);
        if (connected)
            await RefreshFolderAsync();
        else
        {
            ShowEntries([]);
            SetStatus("Connect using a Desktop OAuth client from Google Cloud. Only files authorised for this app will appear.");
        }
    }

    private void OnAccountChanged(GoogleDriveView source)
    {
        if (source == this)
            return;
        ShowEntries([]);
        if (busy)
            accountChanged = true;
        else
            Refresh();
    }

    public void Dispose()
    {
        if (closed)
            return;
        closed = true;
        AccountChanged -= OnAccountChanged;
        lifetime.Cancel();
        if (!busy)
            DisposeConnection();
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
            else if (accountChanged)
            {
                accountChanged = false;
                Refresh();
            }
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
            AccountChanged?.Invoke(this);
            if (folder is not null)
                browse(null);
            else
            {
                ShowEntries([]);
                SetStatus("Disconnected on this device.");
            }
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
            SetStatus("Finish signing in in your web browser. Close this tab to cancel.");
            using var target = Gio.FileHelper.NewForUri(uri.AbsoluteUri);
            using var launch = window.GetDisplay().GetAppLaunchContext();
            if (!await FileApps.LaunchDefault(target, launch))
                throw new GoogleDriveException("Could not open the default web browser for Google sign-in.");
        }, lifetime.Token);
        connected = true;
        AccountChanged?.Invoke(this);
        if (folder is not null)
            browse(null);
        else
            await RefreshFolderAsync();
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

    private async Task RefreshFolderAsync() => ShowEntries(await drive.ListAsync(FolderId, lifetime.Token));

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
        await drive.CreateFolderAsync(FolderId, name, lifetime.Token);
        await RefreshFolderAsync();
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
        await drive.UploadAsync(FolderId, path, target?.Id, lifetime.Token);
        await RefreshFolderAsync();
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
        list.Sensitive = create.Sensitive = upload.Sensitive = connected && !busy;
        download.Sensitive = replace.Sensitive = connected && !busy && Selected is { IsBinary: true };
    }
}
