using StbImageSharp;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>Decodes a locally installed wallpaper without a graphical session or a session bus.</summary>
internal static class GreeterWallpaper
{
    internal const string DefaultPath = "/etc/atomic/login-wallpaper.jpg";

    internal static IconImage? Load(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 32 * 1024 * 1024 ||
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
