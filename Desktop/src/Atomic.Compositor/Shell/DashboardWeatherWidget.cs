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
        var card = Dashboard.WeatherCard(layout.Weather);
        var button = Dashboard.WeatherLocationButton(card);
        DrawGlass(pixels, stride, scale, card, damage);
        var view = frame.Weather;
        var titleWidth = button.H > 0 && card.H < 172 ? button.X - card.X - 32 : card.W - 48;
        Label(pixels, stride, scale, view.Location ?? "Weather", card.X + 24, card.Y + 18, 18, maximum: titleWidth);
        if (view.Forecast is { } forecast && card.H >= 100)
        {
            var temperature = WeatherForecast.Degrees(forecast.Temperature);
            Label(pixels, stride, scale, temperature, card.X + 24, card.Y + 49, 43, Accent);
            var detailX = card.X + Math.Max(114, ShellText.Measure(temperature, 43).Width + 43);
            var available = card.X + card.W - detailX - 24;
            Label(pixels, stride, scale, forecast.Conditions, detailX, card.Y + 60, 16, maximum: available);
            Label(pixels, stride, scale, "Feels like " + WeatherForecast.Degrees(forecast.FeelsLike), detailX,
                card.Y + 84, 13, Secondary, available);
            var extremes = "High " + WeatherForecast.Degrees(forecast.High) + "  Low " + WeatherForecast.Degrees(forecast.Low);
            var extremesWidth = button.X - card.X - 32;
            if (button.H > 0 && card.H >= 172) Label(pixels, stride, scale, extremes, card.X + 24, card.Y + 118, 14, Secondary, extremesWidth);
            DrawLink(view.Status.Length == 0 ? "Open-Meteo" : "Open-Meteo · last available", false, pixels, frame, card);
        }
        else if (card.H >= 74)
        {
            Label(pixels, stride, scale, view.Status, card.X + 24, card.Y + 54, 15, Secondary, card.W - 48);
        }

        if (view.BomUrl is not null)
        {
            DrawLink("BOM forecast ↗", true, pixels, frame, card);
        }

        if (button.H > 0)
        {
            var hovered = frame.Pointer is { } mouse && button.Contains(mouse.X, mouse.Y);
            Chrome.BlendRoundedRect(pixels, stride, button, 8, hovered ? 0x45C4E3FFu : 0x25C4E3FFu, scale, damage);
            CenteredLabel(pixels, stride, scale, button.W >= 118 ? "Change location" : "Location…", button, 13);
        }
    }

    private static void DrawLink(string text, bool right, Span<byte> pixels, in DashboardWidgetFrame frame, Rect card)
    {
        var link = Dashboard.WeatherLink(card, right);
        if (link.H == 0) return;
        var hovered = frame.Pointer is { } mouse && link.Contains(mouse.X, mouse.Y);
        var x = right ? link.X + Math.Max(0, link.W - ShellText.Measure(text, 12).Width) : link.X;
        Label(pixels, frame.Stride, frame.Scale, text, x, link.Y + 3, 12, hovered ? Text : Secondary, link.W);
    }
}
