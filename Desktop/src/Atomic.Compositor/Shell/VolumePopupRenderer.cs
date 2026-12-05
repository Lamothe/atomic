using Atomic.Desktop.Protocol;

#if ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class VolumePopupRenderer : IVolumePopupRenderer
{
    private const int MaximumWidth = 276;
    private const int Height = 56;
    private const int Padding = 20;
    private const int LabelSize = 13;

    // Only the render loop uses the cached image, which it blits clipped to damage.
    private (AudioLevel? Level, int Width, int Scale) _painted;
    private byte[] _image = [];

    public Rect Bounds(int width, int height)
    {
        var cardWidth = Math.Min(MaximumWidth, width - 32);
        if (cardWidth < 136 || height < Height)
        {
            return default;
        }

        return new Rect((width - cardWidth) / 2, Math.Max(0, height - Shell.BarHeight - 16 - Height), cardWidth, Height);
    }

    public void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage, AudioLevel? level)
    {
        var bounds = Bounds(width / scale, height / scale);
        var area = bounds.ToDamage(scale);
        if (area.IsEmpty || !area.Intersects(damage))
        {
            return;
        }

        var imageStride = area.W * 4;
        var key = (level, bounds.W, scale);
        if (_painted != key)
        {
            var length = imageStride * area.H;
            if (_image.Length == length)
            {
                Array.Clear(_image);
            }
            else
            {
                _image = new byte[length];
            }

            Paint(level, bounds.W, area.W, area.H, imageStride, scale);
            _painted = key;
        }

        Blitter.Blit(pixels, width, height, stride, _image, area.W, area.H, imageStride,
            ShmFormats.Argb8888, area.X, area.Y, area.W, area.H, damage);
    }

    private void Paint(AudioLevel? level, int width, int imageWidth, int imageHeight, int stride, int scale)
    {
        Chrome.DrawPanel(_image, imageWidth, imageHeight, stride, new Rect(0, 0, width, Height), scale);
        var muted = level is { IsMuted: true };
        var ink = level is null || muted ? Chrome.PanelSecondaryText : Chrome.PanelText;
        const int centreY = Height / 2;
        PowerIcons.Draw(_image, imageWidth, imageHeight, stride, muted ? PowerGlyph.SpeakerMuted : PowerGlyph.Speaker,
            Padding + 8, centreY, ink, scale, size: 18);

        var label = level is { } current ? $"{current.Percent}%" : "…";
        var labelX = width - Padding - ShellText.Measure(label, LabelSize).Width;
        var labelY = centreY - ShellText.LineHeight(LabelSize) / 2;
        ShellText.DrawText(_image, imageWidth, imageHeight, stride, label, labelX * scale, labelY * scale, ink, LabelSize, scale);

        var trackLabelX = level is null ? width - Padding - ShellText.Measure("00%", LabelSize).Width : labelX;
        var track = new Rect(Padding + 29, centreY - 3, trackLabelX - Padding - 42, 6);
        SettingsPanel.DrawSliderShape(_image, imageWidth, imageHeight, stride, track, 0xFF55555F, scale);
        if (level is { IsMuted: false } confirmed)
        {
            var fill = track with { W = track.W * Math.Clamp(confirmed.Percent, 0, 100) / 100 };
            SettingsPanel.DrawSliderShape(_image, imageWidth, imageHeight, stride, fill, Chrome.AccentBlue, scale);
        }
    }
}
