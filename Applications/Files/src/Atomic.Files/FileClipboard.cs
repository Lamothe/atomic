using System.Runtime.InteropServices;
using System.Text;

namespace Atomic.Files;

internal sealed class FileClipboard(Gdk.Clipboard clipboard)
{
    private const string GnomeFiles = "x-special/gnome-copied-files";
    private const string UriList = "text/uri-list";
    private static readonly Gio.Internal.AsyncReadyCallback CompleteRead = OnRead;
    private Gio.File[] ownFiles = [];
    private bool ownCut;
    private Gdk.ContentProvider? ownProvider;

    public void Write(Gio.File[] locations, bool cut)
    {
        var uris = FileSystem.UriList(locations);
        using var special = Provider(GnomeFiles, (cut ? "cut\n" : "copy\n") + uris.Replace("\r\n", "\n"));
        using var uriList = Provider(UriList, uris);
        using var text = Provider("text/plain;charset=utf-8", uris);
        // The union takes ownership of one reference to each provider.
        IntPtr[] handles = [Reference(special), Reference(uriList), Reference(text)];
        var combined = new Gdk.ContentProvider(new Gdk.Internal.ContentProviderHandle(
            Gdk.Internal.ContentProvider.NewUnion(handles, (uint)handles.Length), true));
        if (!clipboard.SetContent(combined))
        {
            combined.Dispose();
            return;
        }
        ownProvider?.Dispose();
        ownProvider = combined;
        ownFiles = locations;
        ownCut = cut;
    }

    public async Task<(Gio.File[] Files, bool Move)> Read()
    {
        if (OwnsClipboard())
            return (ownFiles, ownCut);

        var formats = clipboard.GetFormats();
        if (!formats.ContainMimeType(GnomeFiles) && !formats.ContainMimeType(UriList))
            return (FileSystem.ParseUriList(await clipboard.ReadTextAsync() ?? ""), false);

        using var types = GLib.Internal.Utf8StringArrayNullTerminatedOwnedHandle.Create([GnomeFiles, UriList]);
        var read = new TaskCompletionSource<(Gio.InputStream Stream, string Type)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var state = GCHandle.Alloc(read);
        try
        {
            Gdk.Internal.Clipboard.ReadAsync(clipboard.Handle.DangerousGetHandle(), types, 0,
                IntPtr.Zero, CompleteRead, GCHandle.ToIntPtr(state));
        }
        catch
        {
            state.Free();
            throw;
        }

        var (stream, type) = await read.Task;
        using (stream)
        {
            var text = await Task.Run(() => ReadContents(stream));
            var move = type == GnomeFiles && text.StartsWith("cut\n", StringComparison.Ordinal);
            return (FileSystem.ParseUriList(text), move);
        }
    }

    public void ClearMove(Gio.File[] locations)
    {
        if (locations != ownFiles || !OwnsClipboard())
            return;
        clipboard.SetContent(null);
        ownProvider?.Dispose();
        ownProvider = null;
        ownFiles = [];
        ownCut = false;
    }

    private bool OwnsClipboard() => ownProvider is not null && clipboard.IsLocal() &&
        clipboard.GetContent()?.Handle.DangerousGetHandle() == ownProvider.Handle.DangerousGetHandle();

    private static Gdk.ContentProvider Provider(string mime, string value)
    {
        using var bytes = GLib.Bytes.New(Encoding.UTF8.GetBytes(value));
        return Gdk.ContentProvider.NewForBytes(mime, bytes);
    }

    private static IntPtr Reference(Gdk.ContentProvider provider) =>
        GObject.Internal.Object.Ref(provider.Handle.DangerousGetHandle());

    private static string ReadContents(Gio.InputStream stream)
    {
        using var buffer = new MemoryStream();
        const int limit = 16 * 1024 * 1024;
        while (buffer.Length < limit)
        {
            GLib.Bytes chunk;
            try
            {
                chunk = stream.ReadBytes(65536, null);
            }
            catch (ArgumentOutOfRangeException)
            {
                // An empty chunk at end-of-stream makes the GirCore Bytes
                // constructor throw instead of returning a zero-length chunk.
                return Encoding.UTF8.GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            }
            using (chunk)
            {
                var length = chunk.GetSize();
                if (length == 0)
                    return Encoding.UTF8.GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                buffer.Write(chunk.GetRegionSpan<byte>(0, length));
            }
        }
        throw new IOException("The clipboard contains too many file paths.");
    }

    private static void OnRead(IntPtr source, IntPtr result, IntPtr data)
    {
        var state = GCHandle.FromIntPtr(data);
        var read = (TaskCompletionSource<(Gio.InputStream, string)>)state.Target!;
        state.Free();
        try
        {
            var stream = Gdk.Internal.Clipboard.ReadFinish(source, result, out var type, out var error);
            if (stream == IntPtr.Zero)
            {
                using var failure = new GLib.Error(error);
                throw new IOException(failure.Message);
            }
            read.SetResult((new Gio.InputStream(new Gio.Internal.InputStreamHandle(stream, true)), type.ConvertToString()));
        }
        catch (Exception error)
        {
            read.TrySetException(error);
        }
    }
}
