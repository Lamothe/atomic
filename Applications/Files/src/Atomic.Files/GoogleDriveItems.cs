using System.Text;
using Atomic.Drive;

namespace Atomic.Files;

internal static class GoogleDriveItems
{
    private const string IdAttribute = "atomic::google-drive-id";

    public static Gio.FileInfo ToFileInfo(GoogleDriveEntry item)
    {
        var info = Gio.FileInfo.New();
        info.SetAttributeString(IdAttribute, item.Id);
        info.SetName(item.Name);
        info.SetDisplayName(item.Name);
        info.SetFileType(item.IsFolder ? Gio.FileType.Directory : Gio.FileType.Regular);
        var mime = item.IsFolder ? "inode/directory" : item.MimeType;
        info.SetContentType(mime);
        info.SetIcon(Gio.Functions.ContentTypeGetIcon(mime));
        info.SetSymbolicIcon(Gio.Functions.ContentTypeGetSymbolicIcon(mime));
        if (item.Size is >= 0 and { } size)
            info.SetSize(size);
        if (item.ModifiedTime?.ToUnixTimeSeconds() is >= 0 and { } modified)
            info.SetAttributeUint64("time::modified", (ulong)modified);
        return info;
    }

    public static string? TryId(Gio.FileInfo entry) => entry.GetAttributeString(IdAttribute);

    public static string Id(Gio.FileInfo entry) => TryId(entry) ?? throw new GoogleDriveException("The Google Drive file ID is unavailable.");

    public static bool IsDownloadable(Gio.FileInfo entry) => entry.GetFileType() == Gio.FileType.Regular &&
        entry.GetContentType() is { } type && !type.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal);

    public static string DownloadName(string name)
    {
        var safe = string.Concat(name.Select(c => c == '/' || char.IsControl(c) ? '_' : c)).Trim();
        return safe.Length == 0 || safe is "." or ".." || Encoding.UTF8.GetByteCount(safe) > 255 ? "Download" : safe;
    }
}
