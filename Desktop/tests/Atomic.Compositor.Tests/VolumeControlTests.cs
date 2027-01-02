using System.Buffers.Binary;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Tests;

public class VolumeControlTests
{
    [Fact]
    public void DefaultNode_MapsEachSliderToItsPipeWireDefault()
    {
        Assert.Equal("@DEFAULT_AUDIO_SINK@", WpctlVolumeControl.DefaultNode(AudioEndpoint.Output));
        Assert.Equal("@DEFAULT_AUDIO_SOURCE@", WpctlVolumeControl.DefaultNode(AudioEndpoint.Input));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void VolumePopup_SmoothsBothSliderEndsInsideTheTrack(int scale)
    {
        const uint trackColour = 0xFF55555F;
        const int width = 360, height = 220;
        var stride = width * scale * 4;
        var pixels = new byte[stride * height * scale];
        var renderer = new VolumePopupRenderer();
        renderer.Draw(pixels, width * scale, height * scale, stride, scale,
            DamageRect.For(width * scale, height * scale), new AudioLevel(40, false));

        var card = renderer.Bounds(width, height);
        var trackTop = (card.Y + card.H / 2 - 3) * scale;
        var trackLeft = (card.X + 49) * scale;
        var trackWidth = card.W - 82 - ShellText.Measure("40%", 13).Width;
        var trackRight = trackLeft + trackWidth * scale;
        var fillRight = trackLeft + trackWidth * 40 / 100 * scale;
        uint Pixel(int x, int y) => BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(y * stride + x * 4));

        var trackCap = Pixel(trackRight - 2 * scale - 1, trackTop);
        Assert.NotEqual(Chrome.PanelBackground, trackCap);
        Assert.NotEqual(trackColour, trackCap);
        var fillCap = Pixel(fillRight - 2 * scale - 1, trackTop);
        Assert.NotEqual(trackColour, fillCap);
        Assert.NotEqual(Chrome.AccentBlue, fillCap);
        Assert.Equal(Chrome.PanelBackground, Pixel(trackLeft + 3 * scale, trackTop + 6 * scale));
        Assert.Equal(Chrome.PanelBackground, Pixel(trackRight - 4 * scale, trackTop + 6 * scale));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void KeyboardVolumeIndicatorUsesTaskbarGlassInFullAndPartialRepaints(int scale)
    {
        const int width = 640, height = 400;
        var rasterWidth = width * scale;
        var rasterHeight = height * scale;
        var stride = rasterWidth * 4;
        var full = DamageRect.For(rasterWidth, rasterHeight);
        var shell = new Shell();
        var scene = new Scene { OutputSize = (width, height), Scale = scale, Shell = shell };
        var desktop = new byte[stride * rasterHeight];
        scene.RenderRegion(desktop, rasterWidth, rasterHeight, stride, 0, full, includePointer: false);
        var bounds = shell.Taskbar.VolumePopupRenderer.Bounds(width, height);
        var expected = (byte[])desktop.Clone();
        new DesktopBackdropBlur().Apply(desktop, rasterWidth, rasterHeight, stride, scale, expected, stride);
        var glass = new FrostedGlass(tinted: false, lightFinish: true);
        glass.Prepare(expected, rasterWidth, rasterHeight, stride, FrostedGlass.BlurRadius * scale, bounds.ToDamage(scale));
        glass.Draw(expected, stride, bounds, Chrome.PanelRadius, scale, full);

        shell.VolumePopup.Show(new AudioLevel(35, false));
        var actual = new byte[desktop.Length];
        scene.RenderRegion(actual, rasterWidth, rasterHeight, stride, 1, full, includePointer: false);
        var sample = (bounds.Y + 4) * scale * stride + (bounds.X + 24) * scale * 4;
        Assert.True(expected.AsSpan(sample, (bounds.W - 48) * scale * 4)
            .SequenceEqual(actual.AsSpan(sample, (bounds.W - 48) * scale * 4)));

        var partial = bounds.ToDamage(scale);
        scene.RenderRegion(desktop, rasterWidth, rasterHeight, stride, 2, partial, includePointer: false);
        Assert.Equal(actual, desktop);
    }

    [Fact]
    public void MediaKeys_ShowUpdatedVolumeAndClearItAfterTheLastKey()
    {
        const int width = 640, height = 400, scale = 2;
        const int physicalWidth = width * scale, physicalHeight = height * scale, stride = physicalWidth * 4;
        long now = 0;
        using var allowAdjustment = new ManualResetEventSlim();
        var shell = new Shell(volumeControl: new Audio(allowAdjustment));
        var scene = new Scene { Now = () => Interlocked.Read(ref now), OutputSize = (width, height), Scale = scale, Shell = shell };
        var router = new InputRouter(scene, new SeatState(), () => { }, shell);
        var popup = shell.Taskbar.VolumePopupRenderer.Bounds(width, height).ToDamage(scale);
        var sample = (popup.Y + popup.H / 2) * stride + (popup.X + 60 * scale) * 4;
        var pixels = new byte[stride * physicalHeight];
        var damage = new DamageRect[DamageTracker.Capacity];

        scene.Render(pixels, physicalWidth, physicalHeight, stride, frame: 0);
        var desktop = (byte[])pixels.Clone();
        scene.TakeDamage(physicalWidth, physicalHeight, damage);

        router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyVolumeUp, InputConstants.KeyPressed));
        try
        {
            Assert.Equal(1, scene.TakeDamage(physicalWidth, physicalHeight, damage));
            Assert.Equal(popup, damage[0]);
            scene.RenderRegion(pixels, physicalWidth, physicalHeight, stride, frame: 1, damage[0]);
            Assert.NotEqual(BinaryPrimitives.ReadUInt32LittleEndian(desktop.AsSpan(sample)),
                BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(sample)));
            Assert.NotEqual(Chrome.AccentBlue, BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(sample)));
        }
        finally
        {
            allowAdjustment.Set();
        }
        CompositorSessionTests.WaitFor(() => scene.TakeDamage(physicalWidth, physicalHeight, damage), count => count == 1);
        Assert.Equal(popup, damage[0]);
        scene.RenderRegion(pixels, physicalWidth, physicalHeight, stride, frame: 2, damage[0]);
        Assert.Equal(Chrome.AccentBlue, BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(sample)));

        Interlocked.Exchange(ref now, 1000);
        router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyMute, InputConstants.KeyPressed));
        CompositorSessionTests.WaitFor(() => scene.TakeDamage(physicalWidth, physicalHeight, damage), count => count == 1);
        Assert.Equal(popup, damage[0]);
        scene.RenderRegion(pixels, physicalWidth, physicalHeight, stride, frame: 3, damage[0]);
        Assert.NotEqual(Chrome.AccentBlue, BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(sample)));

        Interlocked.Exchange(ref now, VolumePopup.VisibleMilliseconds);
        Assert.Equal(0, scene.TakeDamage(physicalWidth, physicalHeight, damage));
        Interlocked.Exchange(ref now, 1000 + VolumePopup.VisibleMilliseconds);
        Assert.Equal(1, scene.TakeDamage(physicalWidth, physicalHeight, damage));
        Assert.Equal(popup, damage[0]);
        scene.RenderRegion(pixels, physicalWidth, physicalHeight, stride, frame: 4, damage[0]);
        Assert.Equal(desktop, pixels);
    }

    private sealed class Audio(ManualResetEventSlim allowAdjustment) : IVolumeControl
    {
        private AudioLevel _level = new(0, false);

        public AudioLevel? ReadLevel(AudioEndpoint endpoint) => _level;
        public bool SetPercent(AudioEndpoint endpoint, int percent) => false;

        public bool ApplyShortcut(AudioEndpoint endpoint, VolumeShortcut shortcut)
        {
            if (!allowAdjustment.Wait(TimeSpan.FromSeconds(5)))
            {
                return false;
            }
            _level = shortcut == VolumeShortcut.ToggleMute ? _level with { IsMuted = true } : new AudioLevel(70, false);
            return true;
        }
    }
}
