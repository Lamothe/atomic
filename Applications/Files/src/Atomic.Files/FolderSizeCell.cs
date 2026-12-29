namespace Atomic.Files;

internal sealed class FolderSizeCell
{
    private static readonly SemaphoreSlim CountSlots = new(4);
    private readonly Gtk.Label label;
    private Gio.File? folder;
    private Gio.FileMonitor? monitor;
    private CancellationTokenSource? request;
    private bool showHidden;
    private uint refreshTimer;

    public FolderSizeCell(Gtk.Label label)
    {
        this.label = label;
        label.OnMap += (_, _) => LoadFolderCount();
        label.OnUnmap += (_, _) => StopWatching();
    }

    public void Bind(Gio.FileInfo info, bool includeHidden)
    {
        Unbind();
        if (!FileSystem.IsDirectory(info) && info.HasAttribute("standard::size"))
        {
            label.SetText(GLib.Functions.FormatSizeForDisplay(FileSystem.Size(info)));
            return;
        }

        label.SetText("—");
        if (info.GetFileType() != Gio.FileType.Directory ||
            info.GetAttributeObject(FileSystem.FileAttribute) is not Gio.File location || !location.IsNative())
            return;

        folder = location;
        showHidden = includeHidden;
        if (label.GetMapped())
            LoadFolderCount();
    }

    public void Unbind()
    {
        folder = null;
        StopWatching();
    }

    private async void LoadFolderCount()
    {
        if (folder is not { } location || !label.GetMapped())
            return;

        request?.Cancel();
        using var current = new CancellationTokenSource();
        request = current;
        try
        {
            var count = await CountAsync(location, showHidden, current.Token);
            if (request != current)
                return;

            label.SetText(count switch
            {
                null => "—",
                1 => "1 item",
                _ => $"{count:N0} items"
            });
            if (count is not null && monitor is null)
                Watch(location);
        }
        catch (OperationCanceledException) { }
        catch (GLib.GException) when (current.IsCancellationRequested) { }
        catch (GLib.GException)
        {
            if (request == current)
                label.SetText("—");
        }
        finally
        {
            if (request == current)
                request = null;
        }
    }

    private static async Task<long?> CountAsync(
        Gio.File location, bool showHidden, CancellationToken cancellation)
    {
        await CountSlots.WaitAsync(cancellation);
        try
        {
            using var operation = Gio.Cancellable.New();
            using var registration = cancellation.Register(operation.Cancel);
            return await Task.Run(() => FileSystem.CountDirectoryItems(location, showHidden, operation), cancellation);
        }
        finally
        {
            CountSlots.Release();
        }
    }

    private void Watch(Gio.File location)
    {
        try
        {
            monitor = location.MonitorDirectory(Gio.FileMonitorFlags.WatchMoves, null);
            monitor.OnChanged += OnContentsChanged;
        }
        catch (GLib.GException)
        {
            // The count remains available on filesystems that cannot monitor the folder.
        }
    }

    private void OnContentsChanged(Gio.FileMonitor sender, Gio.FileMonitor.ChangedSignalArgs args)
    {
        if (refreshTimer != 0)
            return;

        refreshTimer = GLib.Functions.TimeoutAdd(200, 150, () =>
        {
            refreshTimer = 0;
            LoadFolderCount();
            return false;
        });
    }

    private void StopWatching()
    {
        var previous = request;
        request = null;
        previous?.Cancel();
        if (refreshTimer != 0)
        {
            GLib.Source.Remove(refreshTimer);
            refreshTimer = 0;
        }

        if (monitor is not null)
        {
            monitor.OnChanged -= OnContentsChanged;
            monitor.Cancel();
            monitor.Dispose();
            monitor = null;
        }
    }
}
