using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// The desktop background: one calm dark gradient. The colour-bar test
/// pattern and its moving stripe are gone for good.
/// </summary>
[Collection("Background")]
public class BackgroundTests : IDisposable
{
    [Fact]
    public void Render_PaintsTheCalmGradient()
    {
        var width = 320;
        var height = 180;
        var pixels = new byte[width * height * 4];
        Background.Render(pixels, width, height, width * 4);

        static uint At(byte[] buffer, int stride, int x, int y) =>
            MemoryMarshal.Read<uint>(buffer.AsSpan((y * stride) + (x * 4)));

        Assert.Equal(0xFF222C3A, At(pixels, width * 4, 0, 0));
        Assert.Equal(0xFF181E28, At(pixels, width * 4, 0, height - 1));
    }

    [Fact]
    public void Render_IsOpaqueAndVertical()
    {
        var width = 64;
        var height = 32;
        var pixels = new byte[width * height * 4];
        Background.Render(pixels, width, height, width * 4);

        for (var y = 0; y < height; y++)
        {
            uint rowColour = 0;
            for (var x = 0; x < width; x++)
            {
                var colour = MemoryMarshal.Read<uint>(pixels.AsSpan((y * width * 4) + (x * 4)));
                Assert.Equal(0xFFu, (colour >> 24) & 0xFFu);
                if (x == 0)
                {
                    rowColour = colour;
                }
                else
                {
                    Assert.Equal(rowColour, colour);
                }
            }
        }
    }

    [Fact]
    public void SupervisedSceneUsesBlackWhenWallpaperIsUnavailable()
    {
        const int width = 97, height = 81;
        var scene = new Scene { OutputSize = (width, height), FallbackBackground = 0xFF000000 };
        var pixels = new uint[width * height];
        scene.RenderRegion(MemoryMarshal.AsBytes(pixels.AsSpan()), width, height, width * 4, 0,
            DamageRect.For(width, height), includePointer: false);
        Assert.All(pixels, pixel => Assert.Equal(0xFF000000u, pixel));
    }

    [Theory]
    [InlineData(125, 160, 126)]
    [InlineData(150, 134, 104)]
    [InlineData(200, 101, 79)]
    [InlineData(300, 101, 79)]
    public void Scene_KeepsItsOutputsWallpaperWhenScaleChanges(int percent, int rasterWidth, int rasterHeight)
    {
        const int width = 101, height = 79;
        const uint wallpaper = 0xFFB0653C;
        const uint untouched = 0xFF010203;
        var scene = new Scene { OutputSize = (width, height), WallpaperSize = (width, height) };
        Background.SetWallpaper(Enumerable.Repeat(wallpaper, width * height).ToArray(), width, height);
        if (percent == 150)
        {
            // Another output's physical mode may happen to match the first output's raster.
            Background.SetWallpaper(new uint[rasterWidth * rasterHeight], rasterWidth, rasterHeight);
        }

        CheckFrame(width, height);
        var scale = new OutputScale(percent);
        scene.SetOutputScale(scale, scale.LogicalSize(width, height), (0, 0), () => { });
        CheckFrame(rasterWidth, rasterHeight);
        scene.SetOutputScale(new OutputScale(100), (width, height), (0, 0), () => { });
        CheckFrame(width, height);

        void CheckFrame(int rw, int rh)
        {
            var raster = Enumerable.Repeat(untouched, rw * rh).ToArray();
            var bytes = MemoryMarshal.AsBytes(raster.AsSpan());
            var edge = new DamageRect(rw - 3, rh - 2, 3, 2);
            scene.RenderRegion(bytes, rw, rh, rw * 4, 0, edge, includePointer: false);
            Assert.Equal(wallpaper, raster[^1]);
            Assert.Equal(untouched, raster[^4]);
            Assert.Equal(untouched, raster[0]);

            scene.RenderRegion(bytes, rw, rh, rw * 4, 0, DamageRect.For(rw, rh), includePointer: false);
            if ((rw, rh) != (width, height))
            {
                var scanout = new FractionalScanout(width, height, rw, rh);
                var output = new uint[width * height];
                scanout.Sample(bytes, MemoryMarshal.AsBytes(output.AsSpan()), DamageRect.For(width, height));
                Assert.All(output, pixel => Assert.Equal(wallpaper, pixel));
            }
            else
            {
                Assert.All(raster, pixel => Assert.Equal(wallpaper, pixel));
            }
        }
    }

    public void Dispose() => Background.ClearWallpaper();
}
