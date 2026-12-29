using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Atomic.Files;

internal static class VideoThumbnailer
{
    private const string Library = "libgnome-desktop-4.so.2";
    private const string ModifiedAttribute = "time::modified";
    // One thread-safe factory discovers registered thumbnailers and uses the
    // standard 128 px cache, which covers both Files views.
    private static readonly Lazy<FactoryHandle?> Factory = new(CreateFactory);

    internal static GdkPixbuf.Pixbuf? Load(Gio.File location, string mimeType, int size, Gio.Cancellable cancellation)
    {
        if (cancellation.IsCancelled() || Factory.Value is not { IsInvalid: false } factory)
            return null;

        using var info = location.QueryInfo($"standard::type,{ModifiedAttribute}",
            Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
        if (info.GetFileType() != Gio.FileType.Regular || !info.HasAttribute(ModifiedAttribute))
            return null;

        var uri = location.GetUri();
        var modified = (long)info.GetAttributeUint64(ModifiedAttribute);
        // Another view may have populated the cache since this entry was enumerated.
        var path = Lookup(factory, uri, modified);
        try
        {
            if (FileThumbnailRequest.LoadCached(Marshal.PtrToStringUTF8(path), size) is { } cached)
                return cached;
        }
        finally
        {
            if (path != 0)
                GLib.Internal.Functions.Free(path);
        }

        if (cancellation.IsCancelled() || CanThumbnail(factory, uri, mimeType, modified) == 0)
            return null;

        // Let libgnome-desktop run the registered helper in its sandbox, not in Files.
        var handle = Generate(factory, uri, mimeType, cancellation.Handle, out var error);
        FreeError(error);
        if (handle == 0)
        {
            // Don't record failures caused by scrolling away from a row or closing the view.
            if (!cancellation.IsCancelled())
            {
                CreateFailedThumbnail(factory, uri, modified, cancellation.Handle, out error);
                FreeError(error);
            }
            return null;
        }

        using var pixbuf = new GdkPixbuf.Pixbuf(new GdkPixbuf.Internal.PixbufHandle(handle, ownsHandle: true));
        if (cancellation.IsCancelled())
            return null;

        // A read-only or unavailable cache shouldn't prevent showing the generated preview.
        Save(factory, pixbuf.Handle, uri, modified, cancellation.Handle, out error);
        FreeError(error);
        var scale = (double)size / Math.Max(pixbuf.Width, pixbuf.Height);
        return pixbuf.ScaleSimple(Math.Max(1, (int)Math.Round(pixbuf.Width * scale)),
            Math.Max(1, (int)Math.Round(pixbuf.Height * scale)), GdkPixbuf.InterpType.Bilinear);
    }

    private static FactoryHandle? CreateFactory()
    {
        try
        {
            return NewFactory(size: 0); // GNOME_DESKTOP_THUMBNAIL_SIZE_NORMAL
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static void FreeError(nint error)
    {
        if (error != 0)
            ErrorFree(error);
    }

    private sealed class FactoryHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            GObject.Internal.Object.Unref(handle);
            return true;
        }
    }

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_new")]
    private static extern FactoryHandle NewFactory(int size);

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_lookup")]
    private static extern nint Lookup(FactoryHandle factory, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri, long modified);

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_can_thumbnail")]
    private static extern int CanThumbnail(FactoryHandle factory, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mimeType, long modified);

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_generate_thumbnail")]
    private static extern nint Generate(FactoryHandle factory, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mimeType, SafeHandle cancellation, out nint error);

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_save_thumbnail")]
    private static extern int Save(FactoryHandle factory, SafeHandle pixbuf, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri,
        long modified, SafeHandle cancellation, out nint error);

    [DllImport(Library, EntryPoint = "gnome_desktop_thumbnail_factory_create_failed_thumbnail")]
    private static extern int CreateFailedThumbnail(FactoryHandle factory, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri,
        long modified, SafeHandle cancellation, out nint error);

    [DllImport("libglib-2.0.so.0", EntryPoint = "g_error_free")]
    private static extern void ErrorFree(nint error);
}
