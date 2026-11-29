using StbImageSharp;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>Decodes a locally installed wallpaper without a graphical session or a session bus.</summary>
internal static class GreeterWallpaper
{
    private const int MaxBytes = 32 * 1024 * 1024;
    internal const string SharedPath = "/var/cache/atomic/login-wallpaper.jpg";
    internal const string DefaultPath = "/etc/atomic/login-wallpaper.jpg";

    internal static IconImage? LoadCurrent(string sharedPath = SharedPath, string fallbackPath = DefaultPath) =>
        Load(sharedPath, shared: true) ?? Load(fallbackPath);

    internal static void Publish(string path, string destination = SharedPath)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(destination))
        {
            return;
        }

        var bytes = ReadWallpaper(path);
        if (bytes is null)
        {
            return;
        }

        // The installer creates the writable file inside a root-owned directory
        // so the desktop user can update the image without replacing its inode.
        using var output = File.Open(destination, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        output.Lock(0, 1);
        output.Write(bytes);
        output.SetLength(bytes.Length);
    }

    private static byte[]? ReadWallpaper(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > MaxBytes)
        {
            return null;
        }

        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static IconImage? Load(string path, bool shared = false)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (shared && OperatingSystem.IsLinux())
            {
                stream.Lock(0, 1);
            }
            if (stream.Length > MaxBytes ||
                ImageInfo.FromStream(stream) is not { Width: > 0 and <= 8192, Height: > 0 and <= 8192 } info ||
                (long)info.Width * info.Height > 24_000_000)
            {
                return null;
            }

            stream.Position = 0;
            var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlue);
            var pixels = new uint[image.Width * image.Height];
            for (var i = 0; i < pixels.Length; i++)
            {
                var offset = i * 3;
                pixels[i] = 0xFF000000u | ((uint)image.Data[offset] << 16) |
                    ((uint)image.Data[offset + 1] << 8) | image.Data[offset + 2];
            }

            return new IconImage(pixels, image.Width, image.Height);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
