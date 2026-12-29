namespace Atomic.Files;

internal sealed class FileThumbnailCell
{
    private static readonly SemaphoreSlim DecodeSlots = new(4);
    private readonly Gtk.Image image;
    private readonly int size;
    private FileThumbnailRequest? previewRequest;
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
        previewRequest = FileThumbnailRequest.FromEntry(entry);
        Load();
    }

    internal void Unbind()
    {
        Cancel();
        previewRequest = null;
        loaded = false;
    }

    private void Cancel()
    {
        request?.Cancel();
        request = null;
    }

    private async void Load()
    {
        if (loaded || request is not null || !image.GetMapped() || previewRequest is not { } thumbnail)
            return;

        using var current = new CancellationTokenSource();
        request = current;
        try
        {
            await DecodeSlots.WaitAsync(current.Token);
            try
            {
                using var cancellable = Gio.Cancellable.New();
                using var registration = current.Token.Register(cancellable.Cancel);
                using var preview = await Task.Run(() => thumbnail.Decode(size, cancellable), current.Token);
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
}
