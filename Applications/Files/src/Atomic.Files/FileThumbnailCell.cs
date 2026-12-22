namespace Atomic.Files;

internal sealed class FileThumbnailCell
{
    private static readonly SemaphoreSlim DecodeSlots = new(4);
    private readonly Gtk.Image image;
    private readonly int size;
    private Gio.File? file;
    private string? cachedPath;
    private CancellationTokenSource? request;
    private bool loaded;

    internal FileThumbnailCell(Gtk.Image image, int size)
    {
        this.image = image;
        this.size = size;
        image.OnMap += (_, _) => Load();
        image.OnUnmap += (_, _) => Cancel();
    }

    internal void Bind(Gio.FileInfo entry)
    {
        Unbind();
        Widgets.SetIcon(image, entry.GetIcon(), FileSystem.IsDirectory(entry) ? "folder" : "text-x-generic");
        if (entry.GetAttributeBoolean("thumbnail::is-valid"))
            cachedPath = entry.GetAttributeFilePath("thumbnail::path");
        if (entry.GetFileType() == Gio.FileType.Regular &&
            entry.GetContentType()?.StartsWith("image/", StringComparison.Ordinal) == true &&
            entry.GetAttributeObject(FileSystem.FileAttribute) is Gio.File location && location.IsNative())
            file = location;
        Load();
    }

    internal void Unbind()
    {
        Cancel();
        file = null;
        cachedPath = null;
        loaded = false;
    }

    private void Cancel()
    {
        request?.Cancel();
        request = null;
    }

    private async void Load()
    {
        if (loaded || request is not null || !image.GetMapped() || (file is null && cachedPath is null))
            return;

        using var current = new CancellationTokenSource();
        request = current;
        var location = file;
        var thumbnail = cachedPath;
        try
        {
            await DecodeSlots.WaitAsync(current.Token);
            try
            {
                using var cancellable = Gio.Cancellable.New();
                using var registration = current.Token.Register(cancellable.Cancel);
                using var preview = await Task.Run(() => Decode(location, thumbnail, cancellable), current.Token);
                if (request == current && preview is not null)
                {
                    image.SetFromPixbuf(preview);
                    loaded = true;
                }
            }
            finally
            {
                DecodeSlots.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (GLib.GException) { }
        finally
        {
            if (request == current)
                request = null;
        }
    }

    private GdkPixbuf.Pixbuf? Decode(Gio.File? location, string? thumbnail, Gio.Cancellable cancellation)
    {
        if (thumbnail is not null)
        {
            try
            {
                var preview = GdkPixbuf.Pixbuf.NewFromFileAtScale(thumbnail, size, size, true);
                if (preview is not null)
                    return preview;
            }
            catch (GLib.GException)
            {
                // The shared thumbnail may have disappeared since enumeration.
            }
        }
        if (location is null)
            return null;

        using var stream = location.Read(cancellation);
        return GdkPixbuf.Pixbuf.NewFromStreamAtScale(stream, size, size, true, cancellation);
    }
}
