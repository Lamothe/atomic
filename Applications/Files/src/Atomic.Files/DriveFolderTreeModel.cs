using Atomic.Drive;

namespace Atomic.Files;

// Drive IDs are not GIO paths. Each expanded folder has an API-backed list model.
internal sealed class DriveFolderTreeModel(Func<string, CancellationToken, Task<GoogleDriveEntry[]>> list,
    Action<string> notify) : IDisposable
{
    private sealed class Branch
    {
        public Gio.ListStore Folders { get; } = Gio.ListStore.New(Gio.FileInfo.GetGType());
        public CancellationTokenSource? Pending { get; set; }
        public bool Loaded { get; set; }
    }

    private readonly Dictionary<string, Branch> branches = new(StringComparer.Ordinal);
    private bool closed;

    public Gio.ListModel Children(string folderId) => GetBranch(folderId).Folders;

    public void Load(string folderId, bool refresh = false)
    {
        if (closed)
            return;
        var branch = GetBranch(folderId);
        if (branch.Pending is null && (refresh || !branch.Loaded))
            _ = LoadAsync(folderId, branch);
    }

    private Branch GetBranch(string folderId)
    {
        if (!branches.TryGetValue(folderId, out var branch))
            branches.Add(folderId, branch = new Branch());
        return branch;
    }

    public void Update(string folderId, GoogleDriveEntry[] entries)
    {
        if (closed || !branches.TryGetValue(folderId, out var branch))
            return;
        var pending = branch.Pending;
        branch.Pending = null;
        pending?.Cancel();
        branch.Loaded = true;
        Apply(branch.Folders, entries);
    }

    private async Task LoadAsync(string folderId, Branch branch)
    {
        using var request = new CancellationTokenSource();
        branch.Pending = request;
        try
        {
            var entries = await list(folderId, request.Token);
            if (!closed && branch.Pending == request)
            {
                branch.Loaded = true;
                Apply(branch.Folders, entries);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is GoogleDriveException or IOException or HttpRequestException or
            System.Text.Json.JsonException or OperationCanceledException)
        {
            if (!closed && branch.Pending == request)
                notify(error is GoogleDriveException ? error.Message : "Could not load Google Drive folders.");
        }
        finally
        {
            if (branch.Pending == request)
                branch.Pending = null;
        }
    }

    private static void Apply(Gio.ListStore rows, GoogleDriveEntry[] entries)
    {
        var remaining = new Dictionary<string, GoogleDriveEntry>(StringComparer.Ordinal);
        foreach (var folder in entries.Where(entry => entry.IsFolder))
            remaining.TryAdd(folder.Id, folder);

        // Preserve surviving row objects so refreshing a parent folder doesn't
        // collapse expanded descendants. The sidebar applies the usual sort.
        for (var index = rows.GetNItems(); index > 0; index--)
        {
            var row = (Gio.FileInfo)rows.GetObject(index - 1)!;
            var id = GoogleDriveItems.Id(row);
            if (remaining.TryGetValue(id, out var entry) && entry.Name == row.GetDisplayName())
                remaining.Remove(id);
            else
                rows.Remove(index - 1);
        }
        var additions = remaining.Values.Select(GoogleDriveItems.ToFileInfo).ToArray();
        if (additions.Length != 0)
            rows.Splice(rows.GetNItems(), 0, additions, (uint)additions.Length);
    }

    public void Reset()
    {
        foreach (var branch in branches.Values)
        {
            var pending = branch.Pending;
            branch.Pending = null;
            branch.Loaded = false;
            pending?.Cancel();
            branch.Folders.RemoveAll();
        }
        // GTK can retain the root's child model even while it is collapsed.
        foreach (var id in branches.Keys.Where(id => id != "root").ToArray())
            branches.Remove(id);
    }

    public void Dispose()
    {
        closed = true;
        Reset();
    }
}
