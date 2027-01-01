using Atomic.Drive;

namespace Atomic.Files;

internal static class GoogleDriveTransfers
{
    internal sealed record Download(string Id, string Name);
    internal abstract record UploadItem;
    internal sealed record UploadFile(string Path) : UploadItem;
    internal sealed record UploadFolder(string Name, UploadItem[] Children) : UploadItem;

    public static Download[]? SelectDownloads(IEnumerable<Gio.FileInfo> entries)
    {
        var files = new List<Download>();
        foreach (var entry in entries)
        {
            if (!GoogleDriveItems.IsDownloadable(entry) || GoogleDriveItems.TryId(entry) is not { } id)
                return null;
            files.Add(new Download(id, GoogleDriveItems.DownloadName(entry.GetDisplayName())));
        }
        return files.ToArray();
    }

    public static Task<string[]> UploadPathsAsync(Gio.File[] files, CancellationToken cancellation) => Task.Run(() =>
        files.Select(file => file.GetPath() is { } path &&
            file.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) == Gio.FileType.Regular ? path :
            throw new GoogleDriveException("Choose regular files on this computer to upload.")).ToArray(), cancellation);

    public static async Task UploadAsync(DesktopDriveClient client, string folderId, string[] paths, string? replace,
        CancellationToken cancellation)
    {
        foreach (var path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            await client.UploadAsync(folderId, path, replace, cancellation);
        }
    }

    public static async Task<UploadItem[]> PlanDropUploadAsync(Gio.File[] sources, CancellationToken cancellation)
    {
        using var gioCancellation = Gio.Cancellable.New();
        using var registration = cancellation.Register(gioCancellation.Cancel);
        return await Task.Run(() => sources.Select(source =>
            ReadUploadItem(source, source.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, gioCancellation),
                gioCancellation, cancellation)).ToArray(), cancellation);
    }

    private static UploadItem ReadUploadItem(Gio.File source, Gio.FileType type, Gio.Cancellable gioCancellation,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var name = source.GetBasename();
        if (source.GetPath() is not { } path || string.IsNullOrEmpty(name) || name == "/")
            throw new GoogleDriveException("Choose local files or folders to upload to Google Drive.");
        if (name.Length > 512 || name.Any(char.IsControl))
            throw new GoogleDriveException($"Google Drive does not support the name “{name}”. Rename it before uploading.");
        if (type == Gio.FileType.Regular)
            return new UploadFile(path);
        if (type != Gio.FileType.Directory)
            throw new GoogleDriveException($"Cannot upload “{name}”: symbolic links and special files aren’t supported.");

        using var entries = source.EnumerateChildren("standard::name,standard::type",
            Gio.FileQueryInfoFlags.NofollowSymlinks, gioCancellation);
        var children = new List<UploadItem>();
        while (entries.NextFile(gioCancellation) is { } entry)
        {
            using var info = entry;
            using var child = entries.GetChild(info);
            children.Add(ReadUploadItem(child, info.GetFileType(), gioCancellation, cancellation));
        }
        return new UploadFolder(name, children.ToArray());
    }

    public static async Task UploadDropAsync(DesktopDriveClient client, string parent, UploadItem[] items,
        CancellationToken cancellation)
    {
        // Create folders first so an older Desktop service rejects folder drops before any files are uploaded.
        foreach (var folder in items.OfType<UploadFolder>())
        {
            cancellation.ThrowIfCancellationRequested();
            var id = await client.CreateFolderWithIdAsync(parent, folder.Name, cancellation);
            await UploadDropAsync(client, id, folder.Children, cancellation);
        }
        foreach (var file in items.OfType<UploadFile>())
        {
            cancellation.ThrowIfCancellationRequested();
            await client.UploadAsync(parent, file.Path, null, cancellation);
        }
    }

    public static async Task DownloadAsync(DesktopDriveClient client, string folder, Download[] files, CancellationToken cancellation)
    {
        foreach (var file in files)
        {
            cancellation.ThrowIfCancellationRequested();
            // The client writes atomically and refuses to overwrite an existing file.
            await client.DownloadAsync(file.Id, Path.Combine(folder, file.Name), cancellation);
        }
    }
}
