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

    // Scratch space for painting controls over the glass, clipped to damage.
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

    public void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage, AudioLevel? level, FrostedGlass? glass = null)
    {
        var bounds = Bounds(width / scale, height / scale);
        var area = bounds.ToDamage(scale);
        var clip = area.Intersect(damage);
        if (clip.IsEmpty) return;

        var imageStride = area.W * 4;
        var length = imageStride * area.H;
        if (_image.Length != length) _image = new byte[length];
        if (glass is not null)
        {
            glass.Draw(pixels, stride, bounds, Chrome.PanelRadius, scale, clip);
            // Blend antialiased text and icons over the current glass, not a cached flat fill.
            for (var y = clip.Y; y < clip.Y + clip.H; y++)
            {
                pixels.Slice(y * stride + clip.X * 4, clip.W * 4).CopyTo(
                    _image.AsSpan((y - area.Y) * imageStride + (clip.X - area.X) * 4, clip.W * 4));
            }
        }
        else
        {
            Array.Clear(_image);
            Chrome.DrawPanel(_image, area.W, area.H, imageStride, new Rect(0, 0, bounds.W, Height), scale);
        }
        Paint(level, bounds.W, area.W, area.H, imageStride, scale);
        Blitter.Blit(pixels, width, height, stride, _image, area.W, area.H, imageStride,
            ShmFormats.Argb8888, area.X, area.Y, area.W, area.H, clip);
    }

    private void Paint(AudioLevel? level, int width, int imageWidth, int imageHeight, int stride, int scale)
    {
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
