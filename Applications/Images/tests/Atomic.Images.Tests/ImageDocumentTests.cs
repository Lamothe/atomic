using System.Runtime.InteropServices;

namespace Atomic.Images.Tests;

public sealed class ImageDocumentTests : IDisposable
{
    static ImageDocumentTests() => Gdk.Module.Initialize();

    private readonly string directory = Directory.CreateTempSubdirectory("atomic-image-tests-").FullName;

    [Fact]
    public async Task ExportFlattensOpaqueRedactionAndTranslucentHighlightWithoutSourceMetadata()
    {
        var original = Path.Combine(directory, "original.png");
        var exported = Path.Combine(directory, "export.png");
        using (var pixels = GdkPixbuf.Pixbuf.New(GdkPixbuf.Colorspace.Rgb, true, 8, 64, 48)!)
        {
            pixels.Fill(0x3366cc80);
            Assert.True(pixels.Savev(original, "png", ["tEXt::Comment"], ["sensitive metadata"]));
        }
        var originalBytes = File.ReadAllBytes(original);
        using var document = ImageDocument.Open(original);
        Assert.False(document.Dirty);
        document.Add(new(Tool.Redact, 11, [new(6, 10), new(48, 10)]));
        document.Add(new(Tool.Highlight, 8, [new(24, 29)]));
        Assert.True(document.Dirty);
        await document.SavePng(exported, overwrite: false);
        Assert.False(document.Dirty);
        Assert.Equal(originalBytes, File.ReadAllBytes(original));
        await Assert.ThrowsAsync<IOException>(() => document.SavePng(original, overwrite: true));

        using var output = GdkPixbuf.Pixbuf.NewFromFile(exported)!;
        Assert.Equal((64, 48), (output.Width, output.Height));
        Assert.Null(output.GetOption("tEXt::Comment"));
        Assert.Equal((0, 0, 0, 255), Read(output, 25, 10));
        // No partially transparent dark fringe on the hard redaction edge.
        for (var y = 2; y < 18; y++)
            Assert.Contains(Read(output, 25, y), new[] { (0, 0, 0, 255), Read(output, 63, 47) });
        var clear = Read(output, 63, 47);
        var highlight = Read(output, 24, 29);
        Assert.InRange(highlight.A, clear.A + 1, 254);
        Assert.True(highlight.R > clear.R);
        Assert.Equal(128, clear.A);

        document.Undo();
        Assert.True(document.Dirty);
        Assert.True(document.CanUndo);
        await document.SavePng(exported, overwrite: true);
        using var undrawn = GdkPixbuf.Pixbuf.NewFromFile(exported)!;
        Assert.Equal(clear, Read(undrawn, 24, 29));
    }

    [Fact]
    public async Task ClipboardPngIncludesEditsWithoutSavingOrChangingTheDocument()
    {
        var original = Path.Combine(directory, "original.png");
        using (var pixels = GdkPixbuf.Pixbuf.New(GdkPixbuf.Colorspace.Rgb, true, 8, 64, 48)!)
        {
            pixels.Fill(0x3366cc80);
            Assert.True(pixels.Savev(original, "png", ["tEXt::Comment"], ["sensitive metadata"]));
        }
        var originalBytes = File.ReadAllBytes(original);
        using var document = ImageDocument.Open(original);
        document.Add(new(Tool.Redact, 11, [new(6, 10), new(48, 10)]));
        document.Add(new(Tool.Highlight, 8, [new(24, 29)]));

        using var png = await document.ExportPng();
        using var stream = Gio.MemoryInputStream.NewFromBytes(png);
        using var copied = GdkPixbuf.Pixbuf.NewFromStream(stream, null)!;
        Assert.Equal((64, 48), (copied.Width, copied.Height));
        Assert.Null(copied.GetOption("tEXt::Comment"));
        Assert.Equal((0, 0, 0, 255), Read(copied, 25, 10));
        Assert.Equal(128, Read(copied, 63, 47).A);
        Assert.InRange(Read(copied, 24, 29).A, 129, 254);
        Assert.True(document.Dirty);
        Assert.True(document.CanUndo);
        Assert.Equal(originalBytes, File.ReadAllBytes(original));
        Assert.Single(Directory.EnumerateFiles(directory));
    }

    [Fact]
    public async Task NewCaptureIsUnsavedAndDoesNotNeedAnOriginalFile()
    {
        var original = Path.Combine(directory, "capture.png");
        using (var pixels = GdkPixbuf.Pixbuf.New(GdkPixbuf.Colorspace.Rgb, false, 8, 32, 16)!)
        {
            pixels.Fill(0xf8f8f8ff);
            Assert.True(pixels.Savev(original, "png", null, null));
        }
        using var document = ImageDocument.FromCapture(File.ReadAllBytes(original));
        File.Delete(original);
        Assert.Null(document.SourcePath);
        Assert.True(document.Dirty);
        await document.SavePng(Path.Combine(directory, "only-copy.png"), overwrite: false);
        Assert.False(document.Dirty);
        Assert.Single(Directory.EnumerateFiles(directory));
    }

    private static (int R, int G, int B, int A) Read(GdkPixbuf.Pixbuf pixels, int x, int y)
    {
        var offset = y * pixels.Rowstride + x * pixels.NChannels;
        int Channel(int n) => Marshal.ReadByte(pixels.Pixels, offset + n);
        return (Channel(0), Channel(1), Channel(2), Channel(3));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
