using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Atomic.Desktop.Compositor;

internal sealed class DashboardWeather(Func<WeatherLocation, Task<WeatherForecast>>? fetch = null)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    internal static readonly WeatherLocation DefaultLocation = new("Amaroo, Canberra, Australia", -35.1696, 149.128,
        "https://www.bom.gov.au/places/act/amaroo/forecast/");
    private readonly object _gate = new();
    private DateTimeOffset _refreshAfter;
    private int _generation;
    private volatile WeatherView _view = new(DefaultLocation.Name, null, "Loading weather…", DefaultLocation.BomUrl);

    internal Action? Dirty { get; set; }
    internal WeatherView View => _view;

    internal void Refresh() => _ = RefreshAsync();

    internal Task RefreshAsync()
    {
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow < _refreshAfter) return Task.CompletedTask;
            _refreshAfter = DateTimeOffset.UtcNow.AddMinutes(15);
            return Task.Run(() => UpdateAsync(++_generation));
        }
    }

    private async Task UpdateAsync(int generation)
    {
        var location = DefaultLocation;
        WeatherForecast? cached = null;
        try
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                cached = _view.Forecast;
                if (cached is null) _view = new(location.Name, null, "Loading weather…", location.BomUrl);
            }
            if (cached is null) Dirty?.Invoke();
            var forecast = await (fetch ?? FetchForecast)(location).ConfigureAwait(false);
            Publish(new(location.Name, forecast, "", location.BomUrl), retry: false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            Publish(new(location.Name, cached, "Weather unavailable", location.BomUrl), retry: true);
        }

        void Publish(WeatherView view, bool retry)
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                _view = view;
                if (retry) _refreshAfter = DateTimeOffset.UtcNow.AddMinutes(2);
            }
            Dirty?.Invoke();
        }
    }

    private static async Task<WeatherForecast> FetchForecast(WeatherLocation location)
    {
        var request = FormattableString.Invariant(
            $"https://api.open-meteo.com/v1/forecast?latitude={location.Latitude}&longitude={location.Longitude}&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto");
        return ReadForecast(await Http.GetStringAsync(request).ConfigureAwait(false));
    }

    internal static WeatherForecast ReadForecast(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var current = root.GetProperty("current");
        var daily = root.GetProperty("daily");
        return new WeatherForecast(
            current.GetProperty("temperature_2m").GetDouble(),
            current.GetProperty("apparent_temperature").GetDouble(),
            daily.GetProperty("temperature_2m_max")[0].GetDouble(),
            daily.GetProperty("temperature_2m_min")[0].GetDouble(),
            current.GetProperty("weather_code").GetInt32(),
            current.GetProperty("is_day").GetInt32() == 1);
    }
}

internal sealed record WeatherLocation(string Name, double Latitude, double Longitude, string? BomUrl = null);
internal sealed record WeatherView(string? Location, WeatherForecast? Forecast, string Status, string? BomUrl = null);
internal sealed record WeatherForecast(double Temperature, double FeelsLike, double High, double Low, int Code, bool IsDay)
{
    internal static string Degrees(double value) => Math.Round(value).ToString(CultureInfo.CurrentCulture) + "°";

    internal string Conditions => Code switch
    {
        0 => IsDay ? "Sunny" : "Clear",
        1 or 2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 or 66 or 67 => "Freezing rain",
        61 or 63 or 65 => "Rain",
        71 or 73 or 75 or 77 or 85 or 86 => "Snow",
        80 or 81 or 82 => "Showers",
        95 or 96 or 99 => "Thunderstorms",
        _ => "Current conditions",
    };
}
