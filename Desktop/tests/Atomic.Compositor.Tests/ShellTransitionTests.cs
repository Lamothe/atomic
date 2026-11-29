using System.Buffers.Binary;

namespace Atomic.Desktop.Compositor.Tests;

[Collection("Background")]
public sealed class ShellTransitionTests
{
    private const int Width = 800;
    private const int Height = 600;
    private const int Stride = Width * 4;

    [Fact]
    public void DockSlidesAndReversesWithoutJumping()
    {
        long now = 0;
        var scene = new Scene { AnimateShell = true, Now = () => now, OutputSize = (Width, Height), Shell = new Shell() };
        var shell = scene.Shell!;
        var pixels = new byte[Stride * Height];
        Span<DamageRect> damage = stackalloc DamageRect[DamageTracker.Capacity];
        scene.Render(pixels, Width, Height, Stride, 0);
        scene.TakeDamage(Width, Height, damage);
        var hidden = Pixel(pixels, Width / 2, Height - 20);

        scene.Cursor = (Width / 2, Height - 1);
        scene.TakeDamage(Width, Height, damage);
        Assert.NotNull(scene.UntilShellTransitionTick);
        Assert.Equal(Height, shell.ComputeBarLayout(Width, Height, []).Bounds.Y);
        now = 80;
        Assert.Equal(1, scene.TakeDamage(Width, Height, damage));
        Assert.True(damage[0].H < Height);
        scene.Render(pixels, Width, Height, Stride, 1);
        var mid = Assert.IsType<BarLayout>(shell.LastBarLayout);
        Assert.InRange(mid.Bounds.Y, Height - Shell.BarHeight + 1, Height - 1);
        Assert.Equal(mid.Bounds.Y, shell.ComputeBarLayout(Width, Height, []).Bounds.Y);
        Assert.NotEqual(hidden, Pixel(pixels, Width / 2, Height - 20));

        scene.Cursor = (200, 200);
        scene.Render(pixels, Width, Height, Stride, 2);
        Assert.Equal(mid.Bounds.Y, shell.LastBarLayout?.Bounds.Y);

        now = 240;
        scene.Render(pixels, Width, Height, Stride, 3);
        Assert.Null(scene.UntilShellTransitionTick);
        Assert.Null(shell.LastBarLayout);
        Assert.Equal(hidden, Pixel(pixels, Width / 2, Height - 20));
    }

    [Fact]
    public void DashboardFadesInAndOutOverTheDesktop()
    {
        long now = 0;
        var shell = new Shell { Dashboard = new Dashboard(() => []) };
        var scene = new Scene { AnimateShell = true, Now = () => now, OutputSize = (Width, Height), Shell = shell };
        var pixels = new byte[Stride * Height];
        uint Render()
        {
            scene.Render(pixels, Width, Height, Stride, now);
            return Pixel(pixels, 10, 100);
        }
        var desktop = Render();
        shell.Dashboard.Open();
        Assert.Equal(desktop, Render());

        now = 90;
        var opening = Render();
        now = 180;
        var opened = Render();
        Assert.NotEqual(desktop, opened);
        Assert.Equal(Blitter.MixOpaque(desktop, opened, 128), opening);
        Assert.Null(scene.UntilShellTransitionTick);

        shell.Dashboard.Close();
        Assert.Equal(opened, Render());
        now = 255;
        Assert.Equal(opening, Render());
        now = 330;
        Assert.Equal(desktop, Render());
        now = 340;
        Assert.Equal(desktop, Render());
        Assert.Null(scene.UntilShellTransitionTick);
    }

    private static uint Pixel(byte[] pixels, int x, int y) =>
        BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(y * Stride + x * 4));
}
