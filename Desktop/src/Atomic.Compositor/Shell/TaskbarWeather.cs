using System.Globalization;
using System.Text.Json;

namespace Atomic.Desktop.Compositor;

internal sealed class TaskbarWeather(Func<Task<WeatherForecast>>? fetch = null, TimeProvider? time = null)
{
    internal const string BomUrl = "https://www.bom.gov.au/location/australia/australian-capital-territory/australian-capital-territory/bnsw_pt027-canberra";
    private const string ForecastUrl = "https://api.open-meteo.com/v1/forecast?latitude=-35.1696&longitude=149.128" +
        "&current=temperature_2m,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min" +
        "&temperature_unit=celsius&forecast_days=1&timezone=Australia%2FSydney";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly object _gate = new();
    private DateTimeOffset _refreshAfter;
    private bool _refreshing;
    private volatile WeatherTile _tile = new(null, "Loading weather…");

    internal Action? Dirty { get; set; }
    internal WeatherTile Tile => _tile;
    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    internal Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_refreshing || Now < _refreshAfter) return Task.CompletedTask;
            _refreshing = true;
            return Task.Run(UpdateAsync);
        }
    }

    private async Task UpdateAsync()
    {
        var retry = false;
        try
        {
            var forecast = await (fetch ?? FetchForecast)().ConfigureAwait(false);
            _tile = new(forecast, "");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            retry = true;
            _tile = new(_tile.Forecast, _tile.Forecast is null ? "Weather unavailable" : "Last available");
        }
        finally
        {
            lock (_gate)
            {
                _refreshAfter = Now.AddMinutes(retry ? 2 : 15);
                _refreshing = false;
            }
        }
        Dirty?.Invoke();
    }

    private static async Task<WeatherForecast> FetchForecast() =>
        ReadForecast(await Http.GetStringAsync(ForecastUrl).ConfigureAwait(false));

    internal static WeatherForecast ReadForecast(string json)
    {
        using var document = JsonDocument.Parse(json);
        var current = document.RootElement.GetProperty("current");
        var daily = document.RootElement.GetProperty("daily");
        return new WeatherForecast(
            current.GetProperty("temperature_2m").GetDouble(),
            daily.GetProperty("temperature_2m_min")[0].GetDouble(),
            daily.GetProperty("temperature_2m_max")[0].GetDouble(),
            current.GetProperty("weather_code").GetInt32(),
            current.GetProperty("is_day").GetInt32() == 1);
    }
}

internal sealed record WeatherTile(WeatherForecast? Forecast, string Status)
{
    internal string Temperature => Forecast is { } forecast ? Degrees(forecast.Temperature) : "—";
    internal string Tooltip => Forecast is { } forecast
        ? $"{(Status.Length == 0 ? forecast.Conditions : Status)} · Min {Degrees(forecast.Low)} / Max {Degrees(forecast.High)}"
        : $"Amaroo · {Status}";

    private static string Degrees(double value) => Math.Round(value).ToString(CultureInfo.CurrentCulture) + "°";
}

internal enum WeatherGlyph { Unknown, Sun, Moon, PartlyCloudy, PartlyCloudyNight, Cloud, Fog, Rain, Snow, Storm }

internal sealed record WeatherForecast(double Temperature, double Low, double High, int Code, bool IsDay)
{
    internal (WeatherGlyph Glyph, string Description) Condition => Code switch
    {
        0 => IsDay ? (WeatherGlyph.Sun, "Sunny") : (WeatherGlyph.Moon, "Clear"),
        1 or 2 => (IsDay ? WeatherGlyph.PartlyCloudy : WeatherGlyph.PartlyCloudyNight, "Partly cloudy"),
        3 => (WeatherGlyph.Cloud, "Overcast"),
        45 or 48 => (WeatherGlyph.Fog, "Fog"),
        51 or 53 or 55 => (WeatherGlyph.Rain, "Drizzle"),
        56 or 57 or 66 or 67 => (WeatherGlyph.Rain, "Freezing rain"),
        61 or 63 or 65 => (WeatherGlyph.Rain, "Rain"),
        71 or 73 or 75 or 77 or 85 or 86 => (WeatherGlyph.Snow, "Snow"),
        80 or 81 or 82 => (WeatherGlyph.Rain, "Showers"),
        95 or 96 or 99 => (WeatherGlyph.Storm, "Thunderstorms"),
        _ => (WeatherGlyph.Unknown, "Current conditions"),
    };

    internal string Conditions => Condition.Description;
}
