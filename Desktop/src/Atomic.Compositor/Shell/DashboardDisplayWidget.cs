#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
namespace Atomic.Desktop.DashboardWidgets;
#else
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class DisplayWidget : IDashboardWidget
{
    private readonly DashboardControlCard _card = new();

    public void Draw(Span<byte> pixels, in DashboardWidgetFrame frame)
    {
        var tight = frame.Layout.TightDisplay;
        var display = frame.Display;
        _card.Draw(pixels, frame, frame.Layout.Display, frame.DisplayPanel,
            (target, stride, scale, panel, pointer) => display.DrawControls(target, stride, scale, panel, pointer, tight));
    }
}
