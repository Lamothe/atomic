#if ATOMIC_DASHBOARD_WIDGETS
using Atomic.Desktop.Compositor;
using static Atomic.Desktop.DashboardWidgets.DashboardWidgetChrome;
namespace Atomic.Desktop.DashboardWidgets;
#else
using static Atomic.Desktop.Compositor.DashboardWidgetChrome;
namespace Atomic.Desktop.Compositor;
#endif

internal sealed class WeatherWidget : IDashboardWidget
{
    public void Draw(Span<byte> pixels, in DashboardWidgetFrame frame)
    {
        var (_, _, stride, scale, damage, layout, _, _, _, _, _, _, _, _) = frame;
        var card = layout.Weather with { H = Math.Min(DashboardLayout.WeatherCardHeight, layout.Weather.H) };
        DrawGlass(pixels, stride, scale, card, damage);
        var view = frame.Weather;
        Label(pixels, stride, scale, view.Location ?? "Weather", card.X + 24, card.Y + 18, 18, maximum: card.W - 48);
        if (view.Forecast is { } forecast)
        {
            var temperature = WeatherForecast.Degrees(forecast.Temperature);
            Label(pixels, stride, scale, temperature, card.X + 24, card.Y + 49, 43, Accent);
            var detailX = card.X + Math.Max(114, ShellText.Measure(temperature, 43).Width + 43);
            var available = card.X + card.W - detailX - 24;
            Label(pixels, stride, scale, forecast.Conditions, detailX, card.Y + 60, 16, maximum: available);
            Label(pixels, stride, scale, "Feels like " + WeatherForecast.Degrees(forecast.FeelsLike), detailX,
                card.Y + 84, 13, Secondary, available);
            var extremes = "High " + WeatherForecast.Degrees(forecast.High) + "  Low " + WeatherForecast.Degrees(forecast.Low);
            Label(pixels, stride, scale, extremes, card.X + 24, card.Y + 118, 14, Secondary, card.W - 48);
            DrawLink(view.Status.Length == 0 ? "Open-Meteo" : "Open-Meteo · last available", false, pixels, frame, card);
        }
        else
        {
            Label(pixels, stride, scale, view.Status, card.X + 24, card.Y + 54, 15, Secondary, card.W - 48);
        }

        if (view.BomUrl is not null)
        {
            DrawLink("BOM forecast ↗", true, pixels, frame, card);
        }
    }

    private static void DrawLink(string text, bool right, Span<byte> pixels, in DashboardWidgetFrame frame, Rect card)
    {
        var link = Dashboard.WeatherLink(card, right);
        var hovered = frame.Pointer is { } mouse && link.Contains(mouse.X, mouse.Y);
        if (hovered)
        {
            Chrome.BlendRoundedRect(pixels, frame.Stride, link, 6, 0x1FFFFFFF, frame.Scale, frame.Damage);
        }
        var x = right ? link.X + Math.Max(0, link.W - ShellText.Measure(text, 12).Width) : link.X;
        Label(pixels, frame.Stride, frame.Scale, text, x, link.Y + 3, 12, hovered ? Text : Accent, link.W);
    }
}
