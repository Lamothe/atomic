using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// A decoded icon in the compositor's pixel format: one premultiplied
/// 0xAARRGGBB uint per pixel, the same layout the ARGB blit path expects.
/// </summary>
internal sealed record IconImage(uint[] Pixels, int Width, int Height)
{
    internal void Draw(Span<byte> pixels, int width, int height, int stride, Rect box)
    {
        Blitter.Blit(pixels, width, height, stride, MemoryMarshal.AsBytes<uint>(Pixels), Width, Height,
            Width * 4, ShmFormats.Argb8888, box.X, box.Y, box.W, box.H);
    }
}

/// <summary>
/// Icon decoding through gdk-pixbuf — the shell's only native dependency
/// beyond libc. GdkPixbuf hands back straight RGBA8 rows; they are
/// premultiplied here so the existing source-over blit can composite them.
/// A missing library (or a missing image loader, e.g. SVG on a bare host)
/// simply produces no icon: the taskbar draws its fallback tile.
/// </summary>
internal static class IconLoader
{
    private static bool _missingLogged;

    /// <summary>False when libgdk_pixbuf cannot be loaded on this host.</summary>
    internal static bool Available { get; } = Probe();

    internal static void InitializeLocalVfs()
    {
        const string variable = "GIO_USE_VFS";
        if (!Available || Native.getenv(variable) != IntPtr.Zero || Native.setenv(variable, "local", 0) != 0)
        {
            return;
        }

        // Atomic decodes local files. Some pixbuf loaders use GIO to remove
        // temporary files, which can otherwise block on the desktop metadata
        // daemon. GIO caches the selected backend on first use. Restore the
        // launch environment before any desktop applications are spawned.
        try
        {
            Native.g_vfs_get_default();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // The optional decoder still handles its own load errors.
        }
        finally
        {
            Native.unsetenv(variable);
        }
    }

    private static bool Probe()
    {
        try
        {
            return NativeLibrary.TryLoad("libgdk_pixbuf-2.0.so.0", out var handle) && handle != IntPtr.Zero;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes the image at exactly (size, size), or null on any failure
    /// (missing library, unsupported format, unreadable file).
    /// </summary>
    internal static IconImage? Load(string path, int size)
    {
        if (size <= 0)
        {
            return null;
        }

        if (!Available)
        {
            LogMissing();
            return null;
        }

        try
        {
            var pixbuf = Native.gdk_pixbuf_new_from_file_at_scale(path, size, size, 0, out var error);
            return FromPixbuf(path, pixbuf, error);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            LogMissing();
            return null;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"icon: {path}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Decodes the image at its natural size (the wallpaper path), or null
    /// on any failure — same contract as <see cref="Load"/>.
    /// </summary>
    internal static IconImage? LoadNatural(string path)
    {
        if (!Available)
        {
            LogMissing();
            return null;
        }

        try
        {
            var pixbuf = Native.gdk_pixbuf_new_from_file(path, out var error);
            return FromPixbuf(path, pixbuf, error);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            LogMissing();
            return null;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"icon: {path}: {exception.Message}");
            return null;
        }
    }

    /// <summary>Takes ownership of a decoded pixbuf and converts it, or reports the failure.</summary>
    private static IconImage? FromPixbuf(string path, IntPtr pixbuf, IntPtr error)
    {
        if (pixbuf == IntPtr.Zero)
        {
            LogDecodeFailure(path, error);
            return null;
        }

        try
        {
            var width = Native.gdk_pixbuf_get_width(pixbuf);
            var height = Native.gdk_pixbuf_get_height(pixbuf);
            var rowstride = Native.gdk_pixbuf_get_rowstride(pixbuf);
            var channels = Native.gdk_pixbuf_get_n_channels(pixbuf);
            var hasAlpha = Native.gdk_pixbuf_get_has_alpha(pixbuf) != 0;
            if (width <= 0 || height <= 0 || rowstride < width * channels || channels < 3)
            {
                return null;
            }

            // gdk-pixbuf does NOT pad the last row to rowstride: only
            // (height - 1) * rowstride + width * channels bytes are
            // readable (the contract of gdk_pixbuf_get_pixels), so a
            // rowstride * height copy over-reads the pixel buffer's last
            // row on any padded pixbuf. Copy exactly the safe extent.
            var raw = new byte[PixelByteCount(rowstride, width, height, channels)];
            CopyRawPixels(Native.gdk_pixbuf_get_pixels(pixbuf), raw, rowstride, width, height, channels);

            // Straight RGBA (or RGB) in, premultiplied ARGB uint out.
            var pixels = new uint[width * height];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var offset = (y * rowstride) + (x * channels);
                    uint red = raw[offset];
                    uint green = raw[offset + 1];
                    uint blue = raw[offset + 2];
                    uint alpha = hasAlpha ? raw[offset + 3] : 255u;

                    // Premultiply with rounding — (c * a + 127) / 255 — so
                    // faint colours do not truncate towards zero.
                    pixels[(y * width) + x] = (alpha << 24)
                        | ((((red * alpha) + 127) / 255) << 16)
                        | ((((green * alpha) + 127) / 255) << 8)
                        | (((blue * alpha) + 127) / 255);
                }
            }

            return new IconImage(pixels, width, height);
        }
        finally
        {
            Native.g_object_unref(pixbuf);
        }
    }

    /// <summary>
    /// The documented readable extent of a pixbuf's pixel buffer. Rows may
    /// carry padding (rowstride &gt; width * channels — e.g. any 3-channel
    /// pixbuf 3 wide has rowstride 12), but the LAST row is not padded:
    /// only (height - 1) * rowstride + width * channels bytes exist. A
    /// rowstride * height copy — the classic mistake — over-reads the heap
    /// by the last row's padding.
    /// </summary>
    internal static int PixelByteCount(int rowstride, int width, int height, int channels) =>
        ((height - 1) * rowstride) + (width * channels);

    /// <summary>
    /// Copies the safe extent of the pixbuf's raw pixel bytes into
    /// <paramref name="dest"/>, which must hold at least
    /// <see cref="PixelByteCount"/> bytes. Nothing past that extent is
    /// ever read.
    /// </summary>
    internal static void CopyRawPixels(IntPtr pixels, byte[] dest, int rowstride, int width, int height, int channels) =>
        Marshal.Copy(pixels, dest, 0, PixelByteCount(rowstride, width, height, channels));

    private static void LogMissing()
    {
        if (_missingLogged)
        {
            return;
        }

        _missingLogged = true;
        Console.WriteLine("icon: libgdk_pixbuf-2.0.so.0 unavailable; taskbar icons fall back to text tiles");
    }

    /// <summary>
    /// A decode failure is never silent: the GError's message is logged
    /// before it is freed, so a fallback tile on screen has a matching
    /// line in the log saying exactly why. GError is {GQuark domain;
    /// gint code; gchar* message} — the message pointer sits at offset 8.
    /// </summary>
    private static void LogDecodeFailure(string path, IntPtr error)
    {
        var message = string.Empty;
        if (error != IntPtr.Zero)
        {
            message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? string.Empty;
            Native.g_error_free(error);
        }

        Console.WriteLine($"icon: {path}: decode failed{(message.Length == 0 ? string.Empty : $": {message}")}");
    }

    /// <summary>The gdk-pixbuf slice of the C ABI (g_object/g_error ride its dependency chain).</summary>
    private static class Native
    {
        private const string Library = "libgdk_pixbuf-2.0.so.0";

        [DllImport("libgio-2.0.so.0")]
        internal static extern IntPtr g_vfs_get_default();

        [DllImport("libc")]
        internal static extern IntPtr getenv(string name);

        [DllImport("libc")]
        internal static extern int setenv(string name, string value, int overwrite);

        [DllImport("libc")]
        internal static extern int unsetenv(string name);

        [DllImport(Library, EntryPoint = "gdk_pixbuf_new_from_file_at_scale")]
        internal static extern IntPtr gdk_pixbuf_new_from_file_at_scale(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
            int width,
            int height,
            int preserveAspectRatio,
            out IntPtr error);

        [DllImport(Library, EntryPoint = "gdk_pixbuf_new_from_file")]
        internal static extern IntPtr gdk_pixbuf_new_from_file(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
            out IntPtr error);

        [DllImport(Library)]
        internal static extern IntPtr gdk_pixbuf_get_pixels(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern int gdk_pixbuf_get_width(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern int gdk_pixbuf_get_height(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern int gdk_pixbuf_get_rowstride(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern int gdk_pixbuf_get_has_alpha(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern int gdk_pixbuf_get_n_channels(IntPtr pixbuf);

        [DllImport(Library)]
        internal static extern void g_object_unref(IntPtr obj);

        [DllImport(Library)]
        internal static extern void g_error_free(IntPtr error);
    }
}
