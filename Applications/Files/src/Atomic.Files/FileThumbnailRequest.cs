namespace Atomic.Files;

internal readonly record struct FileThumbnailRequest(string? CachedPath, Gio.File? Location, string? VideoMimeType)
{
    internal static FileThumbnailRequest? FromEntry(Gio.FileInfo entry)
    {
        var cachedPath = entry.GetAttributeBoolean("thumbnail::is-valid")
            ? entry.GetAttributeFilePath("thumbnail::path") : null;
        if (entry.GetFileType() == Gio.FileType.Regular && entry.GetContentType() is { } contentType &&
            entry.GetAttributeObject(FileSystem.FileAttribute) is Gio.File location && location.IsNative())
        {
            if (contentType.StartsWith("image/", StringComparison.Ordinal))
                return new(cachedPath, location, null);
            if (contentType.StartsWith("video/", StringComparison.Ordinal) || contentType == "application/mxf")
                return new(cachedPath, location, contentType);
        }
        return cachedPath is null ? null : new(cachedPath, null, null);
    }

    internal GdkPixbuf.Pixbuf? Decode(int size, Gio.Cancellable cancellation)
    {
        if (cancellation.IsCancelled())
            return null;
        if (LoadCached(CachedPath, size) is { } preview)
            return preview;
        if (Location is null)
            return null;
        if (VideoMimeType is { } mimeType)
            return VideoThumbnailer.Load(Location, mimeType, size, cancellation);

        using var stream = Location.Read(cancellation);
        return GdkPixbuf.Pixbuf.NewFromStreamAtScale(stream, size, size, true, cancellation);
    }

    internal static GdkPixbuf.Pixbuf? LoadCached(string? path, int size)
    {
        if (path is null)
            return null;
        try
        {
            return GdkPixbuf.Pixbuf.NewFromFileAtScale(path, size, size, true);
        }
        catch (GLib.GException)
        {
            // The shared thumbnail may be corrupt or have disappeared since lookup.
            return null;
        }
    }
}
