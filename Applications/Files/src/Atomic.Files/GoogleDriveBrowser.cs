using Atomic.Drive;

namespace Atomic.Files;

// A provider for the regular Files view. Drive IDs never become local paths or GIO files.
internal sealed class GoogleDriveBrowser(FileWindow owner, string folderId, Action changed, Action returnToRoot) : IDisposable
{
    internal static event Action<GoogleDriveBrowser>? AccountChanged;
    private readonly DesktopDriveClient client = new();
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool reloadPending;
    private GoogleDriveAccess access;

    public Gio.ListStore Model { get; } = Gio.ListStore.New(Gio.FileInfo.GetGType());
    public bool? Connected { get; private set; }
    public bool? PerFileConnected => access.LimitedConnected;
    public bool ReadOnly => access.ReadOnly;
    public bool Busy { get; private set; }
    public bool Loading { get; private set; }
    public string? Error { get; private set; }
    public bool Ready => Connected == true && Error is null && !Busy && !closed;
    public bool CanWrite => Ready && access.CanWriteFiles;
    public bool CanManageLimitedConnection => !closed && !Busy && Connected is not null && PerFileConnected is not null;
    public bool CanConfigurePasswordSync => CanManageLimitedConnection && access.CanConfigurePasswords;

    public void Start()
    {
        AccountChanged += OnAccountChanged;
        Refresh();
    }

    public void Refresh() => _ = RunAsync(async () =>
    {
        access = await GoogleDriveAccess.ReadAsync(client.IsBrowseConnectedAsync, client.IsConnectedAsync, lifetime.Token);
        Connected = access.Connected;
        if (Connected == true)
            await ReadFolderAsync();
        else if (!closed)
            Model.RemoveAll();
    }, listing: true);

    public void ChangeAccount() => _ = RunAsync(async () =>
    {
        if (PerFileConnected == true)
        {
            if (!await owner.Confirm("Disconnect Google Drive?",
                "This removes the limited connection on this device, including access for integrated ATOMIC Browser data.", "Disconnect"))
                return;
            await client.DisconnectAsync(lifetime.Token);
        }
        else
        {
            if (await ChooseClientAsync() is not { } path)
                return;
            await client.ConnectAsync(path, OpenSignInAsync, lifetime.Token);
        }
        NotifyConnectionChanged();
    });

    public void ChangeBrowseAccess() => _ = RunAsync(async () =>
    {
        if (ReadOnly)
        {
            if (!await owner.Confirm("Turn Off Read-only Browsing?",
                "This removes Files’ read-only connection from this device. It doesn’t change Browser’s connection.", "Turn Off"))
                return;
            await client.DisconnectBrowseAsync(lifetime.Token);
        }
        else
        {
            if (!await owner.Confirm("Browse My Drive in ATOMIC Files?",
                "Google will ask you to let Files list and download the contents of My Drive. Files can’t create folders, upload or replace files in this mode. ATOMIC Browser continues to use its own limited sync access.",
                "Continue to Google"))
                return;
            string? path = null;
            if (PerFileConnected != true && (path = await ChooseClientAsync()) is null)
                return;
            await client.ConnectBrowseAsync(path, OpenSignInAsync, lifetime.Token);
        }
        NotifyConnectionChanged();
    });

    private async Task<string?> ChooseClientAsync()
    {
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Choose Google Desktop OAuth Client JSON";
        using var file = await PickAsync(() => picker.OpenAsync(owner.Window));
        return file is null ? null : file.GetPath() ?? throw new GoogleDriveException("Choose a local client JSON file.");
    }

    private async Task OpenSignInAsync(Uri uri)
    {
        owner.Notify("Finish signing in in your web browser. Close the tab to cancel.");
        await OpenBrowserAsync(uri);
    }

    private async Task OpenBrowserAsync(Uri uri)
    {
        using var target = Gio.FileHelper.NewForUri(uri.AbsoluteUri);
        using var launch = owner.Window.GetDisplay().GetAppLaunchContext();
        if (!await FileApps.LaunchDefault(target, launch))
            throw new GoogleDriveException("Could not open the default web browser.");
    }

    public void ConfigurePasswordSync()
    {
        if (!CanConfigurePasswordSync)
            return;
        _ = RunAsync(async () =>
        {
            var policy = await client.GetPasswordPolicyAsync(lifetime.Token);
            var (action, passphrase) = await owner.PromptPasswordSync(policy.Enabled);
            if (action == "disable")
            {
                await client.DisablePasswordSyncAsync(lifetime.Token);
                owner.Notify("Password sync is off on this device. Existing copies were kept.");
            }
            else if (passphrase is not null)
            {
                await client.SetPasswordSyncAsync(passphrase, lifetime.Token);
                owner.Notify("ATOMIC Desktop will sync passwords when integrated Browser is open.");
            }
        });
    }

    public void TestConnection() => _ = RunAsync(async () =>
    {
        if (!await owner.Confirm("Test Google Drive Connection?",
            "ATOMIC will upload one dummy file, download it to verify the contents, and move it to Trash.", "Run Test"))
            return;
        await client.ProbeAsync(lifetime.Token);
        owner.Notify("Google Drive connection test passed.");
    });

    public void CreateFolder(string name) => RunWhenReady(async () =>
    {
        var validName = FileSystem.ValidateName(name);
        reloadPending = true;
        await client.CreateFolderAsync(folderId, validName, lifetime.Token);
    });

    public void UploadFromPicker(Gio.FileInfo? target = null) => RunWhenReady(async () =>
    {
        if (target is not null && !await owner.Confirm("Replace Google Drive File?",
            $"This replaces the contents of “{target.GetDisplayName()}”.", "Replace"))
            return;
        using var picker = Gtk.FileDialog.New();
        picker.Title = target is null ? "Choose a File to Upload" : "Choose the Replacement File";
        using var file = await PickAsync(() => picker.OpenAsync(owner.Window));
        if (file is not null)
            await UploadAsync([file], target is null ? null : GoogleDriveItems.Id(target));
    });

    public void Upload(Gio.File[] files) => RunWhenReady(() => UploadAsync(files, null));

    private async Task UploadAsync(Gio.File[] files, string? replace)
    {
        // Check every source first; do not silently skip folders or move the originals.
        var paths = await Task.Run(() => files.Select(file => file.GetPath() is { } path &&
            file.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) == Gio.FileType.Regular ? path :
            throw new GoogleDriveException("Choose regular files on this computer to upload.")).ToArray(), lifetime.Token);
        reloadPending = true;
        foreach (var path in paths)
            await client.UploadAsync(folderId, path, replace, lifetime.Token);
        owner.Notify(replace is not null ? "File replaced." : paths.Length == 1 ? "File uploaded." : $"{paths.Length} files uploaded.");
    }

    public void Download(Gio.FileInfo entry) => _ = RunAsync(async () =>
    {
        using var picker = Gtk.FileDialog.New();
        picker.Title = "Download Google Drive File";
        picker.InitialName = GoogleDriveItems.DownloadName(entry.GetDisplayName());
        using var destination = await PickAsync(() => picker.SaveAsync(owner.Window));
        if (destination is null)
            return;
        var path = destination.GetPath() ?? throw new GoogleDriveException("Choose a local download destination.");
        await client.DownloadAsync(GoogleDriveItems.Id(entry), path, lifetime.Token, readOnly: ReadOnly);
        owner.Notify("Download complete.");
    });

    public void Open(Gio.FileInfo entry, bool alwaysAsk) => _ = RunAsync(async () =>
    {
        if (!GoogleDriveItems.IsDownloadable(entry))
        {
            var id = Uri.EscapeDataString(GoogleDriveItems.Id(entry));
            await OpenBrowserAsync(new Uri($"https://drive.google.com/open?id={id}"));
            return;
        }
        var runtime = Path.GetDirectoryName(DriveProtocol.SocketPath()) ??
            throw new GoogleDriveException("The ATOMIC Desktop session is not available.");
        var directory = Path.Combine(runtime, $"atomic-drive-open-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, GoogleDriveItems.DownloadName(entry.GetDisplayName()));
        try
        {
            await client.DownloadAsync(GoogleDriveItems.Id(entry), path, lifetime.Token, readOnly: ReadOnly);
            lifetime.Token.ThrowIfCancellationRequested();
            owner.Notify("Opening a downloaded copy. Changes won’t sync to Drive.");
            owner.OpenFile(Gio.FileHelper.NewForPath(path), alwaysAsk, allowExecution: false);
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    });

    private void RunWhenReady(Func<Task> operation)
    {
        if (CanWrite)
            _ = RunAsync(operation);
    }

    private async Task ReadFolderAsync()
    {
        var entries = await client.ListAsync(folderId, lifetime.Token, readOnly: ReadOnly);
        if (closed)
            return;
        var rows = entries.Select(GoogleDriveItems.ToFileInfo).ToArray();
        Model.Splice(0, Model.GetNItems(), rows, (uint)rows.Length);
        owner.DriveFolderLoaded(folderId, entries);
    }

    private void NotifyConnectionChanged()
    {
        AccountChanged?.Invoke(this);
        ReloadAfterConnectionChange();
    }

    private void OnAccountChanged(GoogleDriveBrowser source)
    {
        if (!ReferenceEquals(source, this))
            ReloadAfterConnectionChange();
    }

    private void ReloadAfterConnectionChange()
    {
        if (closed)
            return;
        // Don't reuse an old folder or any selected entries after switching grants.
        if (folderId != "root")
        {
            returnToRoot();
            return;
        }
        Connected = null;
        Model.RemoveAll();
        if (Busy)
            reloadPending = true;
        else
            Refresh();
    }

    private async Task RunAsync(Func<Task> action, bool listing = false)
    {
        if (Busy || closed)
            return;
        Busy = true;
        Loading = listing;
        if (listing)
            Error = null;
        changed();
        try { await action(); }
        catch (Exception error) when (error is GoogleDriveException or IOException or UnauthorizedAccessException or ArgumentException or
            OperationCanceledException or HttpRequestException or System.Text.Json.JsonException or GLib.GException)
        {
            var message = error switch
            {
                GoogleDriveException or IOException or UnauthorizedAccessException or ArgumentException => error.Message,
                OperationCanceledException => "The operation timed out or was cancelled.",
                _ => "Google Drive could not complete the operation. Try again shortly."
            };
            if (error is GLib.GException glib)
                glib.Dispose();
            if (!closed)
            {
                if (listing)
                    Error = message;
                else
                    owner.Notify(message);
            }
        }
        finally
        {
            Busy = Loading = false;
            if (closed)
                DisposeClient();
            else if (reloadPending)
            {
                reloadPending = false;
                Refresh();
            }
            else
                changed();
        }
    }

    private static async Task<Gio.File?> PickAsync(Func<Task<Gio.File?>> pick)
    {
        try { return await pick(); }
        catch (GLib.GException error)
        {
            error.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        if (closed)
            return;
        closed = true;
        AccountChanged -= OnAccountChanged;
        lifetime.Cancel();
        if (!Busy)
            DisposeClient();
    }

    private void DisposeClient()
    {
        client.Dispose();
        lifetime.Dispose();
    }
}
