using Atomic.Drive;

namespace Atomic.Files;

internal static class GoogleDriveTransfers
{
    internal sealed record Download(string Id, string Name);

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
