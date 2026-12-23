#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
using static Atomic.Desktop.DashboardWidgets.DashboardWidgetChrome;
namespace Atomic.Desktop.DashboardWidgets;
#else
using static Atomic.Desktop.Compositor.DashboardWidgetChrome;
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class AudioWidget : IDashboardAudioWidget
{
    private readonly DashboardControlCard _card = new();

    public ISettingsPanel CreateSettings(ISystemActions actions, IVolumeControl volume) => new SettingsPanel(actions, volume, fillWidth: true);

    public void Draw(Span<byte> pixels, in DashboardWidgetFrame frame) =>
        _card.Draw(pixels, frame, frame.Layout.Audio, frame.AudioPanel, frame.Settings.DrawControls);
}

internal sealed class DashboardControlCard
{
    internal delegate void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer);
    private byte[] _visiblePixels = [];

    internal void Draw(Span<byte> pixels, in DashboardWidgetFrame frame, Rect viewport, Rect panel, DrawControls draw)
    {
        var (width, height, stride, scale, damage, pointer) =
            (frame.Width, frame.Height, frame.Stride, frame.Scale, frame.Damage, frame.Pointer);
        if (viewport.W <= 0 || viewport.H <= 0)
        {
            return;
        }
        DrawGlass(pixels, stride, scale, viewport with { H = Math.Min(viewport.H, panel.H) }, damage);
        if (panel.H <= viewport.H)
        {
            draw(pixels, stride, scale, panel, pointer);
            return;
        }

        // Keep the full settings controls available on short displays. Paint
        // only the visible slice over the stationary card background.
        var physical = viewport.Scaled(scale);
        var rowBytes = physical.W * 4;
        var length = rowBytes * physical.H;
        if (_visiblePixels.Length < length)
        {
            _visiblePixels = GC.AllocateUninitializedArray<byte>(length);
        }
        var visible = _visiblePixels.AsSpan(0, length);
        for (var row = 0; row < physical.H; row++)
        {
            pixels.Slice((physical.Y + row) * stride + physical.X * 4, rowBytes).CopyTo(visible.Slice(row * rowBytes, rowBytes));
        }
        (int X, int Y)? localPointer = pointer is { } point && viewport.Contains(point.X, point.Y)
            ? (point.X - viewport.X, point.Y - viewport.Y) : null;
        var localPanel = panel with { X = 0, Y = panel.Y - viewport.Y };
        draw(visible, rowBytes, scale, localPanel, localPointer);
        Blitter.Copy(pixels, width, height, stride, visible, physical.W, physical.H, physical.X, physical.Y, damage);
        var track = new Rect(viewport.X + viewport.W - 8, viewport.Y + 8, 3, viewport.H - 16);
        DrawScrollBar(pixels, stride, scale, damage, track, viewport.H, panel.H, viewport.Y - panel.Y);
    }
}
