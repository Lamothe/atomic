namespace Atomic.Images;

internal enum Tool { View, Highlight, Redact }
internal readonly record struct Point(double X, double Y);
internal sealed record Stroke(Tool Tool, double Width, List<Point> Points);

/// <summary>Annotations are in original image pixels, regardless of the preview scale.</summary>
internal sealed class ImageDocument : IDisposable
{
    private readonly Cairo.ImageSurface source;
    private readonly List<Stroke> strokes = [];
    private Stroke[]? saved;
    public int Width => source.Width;
    public int Height => source.Height;
    public bool CanUndo => strokes.Count != 0;
    public bool Dirty => saved is null || !saved.SequenceEqual(strokes);
    public string? SourcePath { get; }
    public string Name { get; }

    public static ImageDocument Open(string path)
    {
        using var raw = GdkPixbuf.Pixbuf.NewFromFile(path) ?? throw new IOException("This image could not be decoded.");
        using var oriented = raw.ApplyEmbeddedOrientation() ?? throw new IOException("This image could not be oriented.");
        return new ImageDocument(oriented, Path.GetFileName(path), path);
    }

    public static ImageDocument FromCapture(byte[] png)
    {
        using var bytes = GLib.Bytes.New(png);
        using var stream = Gio.MemoryInputStream.NewFromBytes(bytes);
        using var pixels = GdkPixbuf.Pixbuf.NewFromStream(stream, null) ?? throw new IOException("The screenshot could not be decoded.");
        return new ImageDocument(pixels, $"Screenshot {DateTime.Now:yyyy-MM-dd HH-mm-ss}", null);
    }

    internal ImageDocument(GdkPixbuf.Pixbuf pixels, string name, string? sourcePath)
    {
        Name = name;
        SourcePath = sourcePath;
        saved = sourcePath is null ? null : [];
        source = new Cairo.ImageSurface(Cairo.Format.Argb32, pixels.Width, pixels.Height);
        if (source.Status != Cairo.Status.Success)
        {
            var status = source.Status;
            source.Dispose();
            throw new IOException($"Could not create an image surface: {status}.");
        }
        using var context = new Cairo.Context(source);
        Gdk.Functions.CairoSetSourcePixbuf(context, pixels, 0, 0);
        context.Paint();
    }

    public void Add(Stroke stroke) => strokes.Add(stroke);

    public void Undo()
    {
        if (CanUndo)
            strokes.RemoveAt(strokes.Count - 1);
    }

    public void Draw(Cairo.Context context, Stroke? pending = null)
    {
        context.Save();
        context.Rectangle(0, 0, Width, Height);
        context.Clip();
        context.SetSourceSurface(source, 0, 0);
        context.Paint();
        foreach (var stroke in strokes)
            DrawStroke(context, stroke);
        if (pending is not null)
            DrawStroke(context, pending);
        context.Restore();
    }

    private static void DrawStroke(Cairo.Context context, Stroke stroke)
    {
        if (stroke.Tool == Tool.Redact)
        {
            // Every covered output pixel must be fully opaque, including at the edges.
            context.Antialias = Cairo.Antialias.None;
            context.SetSourceRgb(0, 0, 0);
        }
        else
        {
            context.Antialias = Cairo.Antialias.Default;
            context.SetSourceRgba(1, 0.82, 0.07, 0.40);
        }

        var start = stroke.Points[0];
        context.NewPath();
        if (stroke.Points.Count == 1)
        {
            context.Arc(start.X, start.Y, stroke.Width / 2, 0, 2 * Math.PI);
            context.Fill();
            return;
        }
        context.LineCap = Cairo.LineCap.Round;
        context.LineJoin = Cairo.LineJoin.Round;
        context.LineWidth = stroke.Width;
        context.MoveTo(start.X, start.Y);
        foreach (var point in stroke.Points.Skip(1))
            context.LineTo(point.X, point.Y);
        context.Stroke();
    }

    public async Task<GLib.Bytes> ExportPng()
    {
        using var flattened = RenderFlattened();
        return await Task.Run(() =>
        {
            using var pixels = GetRenderedPixels(flattened);
            using var texture = Gdk.Texture.NewForPixbuf(pixels);
            return texture.SaveToPngBytes() ?? throw new IOException("Could not encode the PNG.");
        });
    }

    public async Task SavePng(string path, bool overwrite)
    {
        path = Path.GetFullPath(path);
        if (path == SourcePath)
            throw new IOException("Choose a different filename to keep the original image unchanged.");

        using var flattened = RenderFlattened();
        await Task.Run(() => WritePng(flattened, path, overwrite));
        saved = [.. strokes];
    }

    private Cairo.ImageSurface RenderFlattened()
    {
        var flattened = new Cairo.ImageSurface(Cairo.Format.Argb32, Width, Height);
        try
        {
            using var context = new Cairo.Context(flattened);
            Draw(context);
            if (context.Status != Cairo.Status.Success)
                throw new IOException($"Could not render the PNG: {context.Status}.");
            return flattened;
        }
        catch
        {
            flattened.Dispose();
            throw;
        }
    }

    // Export freshly rendered pixels, never the original metadata or an editable layer.
    private static GdkPixbuf.Pixbuf GetRenderedPixels(Cairo.ImageSurface flattened) =>
        Gdk.Functions.PixbufGetFromSurface(flattened, 0, 0, flattened.Width, flattened.Height) ??
        throw new IOException("Could not render the PNG.");

    private static void WritePng(Cairo.ImageSurface flattened, string path, bool overwrite)
    {
        using var pixels = GetRenderedPixels(flattened);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".atomic-image-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (new FileStream(temporary, options)) { }
        try
        {
            if (!pixels.Savev(temporary, "png", null, null))
                throw new IOException("Could not write the PNG.");
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose() => source.Dispose();
}
