using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Atomic.Desktop.Compositor;

internal sealed class DashboardWeather(string? locationPath = null, Func<WeatherLocation, Task<WeatherForecast>>? fetch = null)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    internal static readonly WeatherLocation DefaultLocation = new("Amaroo, Canberra, Australia", -35.1696, 149.128,
        "https://www.bom.gov.au/places/act/amaroo/forecast/");
    private static readonly JsonSerializerOptions LocationJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly object _gate = new();
    private DateTimeOffset _refreshAfter;
    private int _generation;
    private WeatherLocation? _location;
    private volatile WeatherView _view = new(DefaultLocation.Name, null, "Loading weather…", DefaultLocation.BomUrl);

    internal Action? Dirty { get; set; }
    internal WeatherView View => _view;

    internal static string ConfigurationPath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!Path.IsPathFullyQualified(config ?? ""))
        {
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(config!, "atomic", "dashboard-weather.json");
    }

    internal void Refresh() => _ = RefreshAsync();

    internal Task RefreshAsync()
    {
        if (locationPath is null) return Task.CompletedTask;
        lock (_gate)
        {
            return DateTimeOffset.UtcNow < _refreshAfter ? Task.CompletedTask : QueueRefresh(locationPath);
        }
    }

    internal Task SaveLocationAsync(WeatherLocation location)
    {
        var path = locationPath ?? throw new InvalidOperationException("The weather settings path is unavailable.");
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(location, LocationJson));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return QueueRefresh(path);
        }
    }

    // Called under _gate. A user change supersedes even an in-flight forecast.
    private Task QueueRefresh(string path)
    {
        _refreshAfter = DateTimeOffset.UtcNow.AddMinutes(15);
        var generation = ++_generation;
        return Task.Run(() => UpdateAsync(path, generation));
    }

    private async Task UpdateAsync(string path, int generation)
    {
        WeatherLocation? location = null;
        WeatherForecast? cached = null;
        try
        {
            location = LoadLocation(path);
            lock (_gate)
            {
                if (generation != _generation) return;
                cached = _location == location ? _view.Forecast : null;
                _location = location;
                if (cached is null) _view = new(location.Name, null, "Loading weather…", location.BomUrl);
            }
            if (cached is null) Dirty?.Invoke();
            var forecast = await (fetch ?? FetchForecast)(location).ConfigureAwait(false);
            Publish(new(location.Name, forecast, "", location.BomUrl), retry: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or
            OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            Publish(new(location?.Name, cached, "Weather unavailable", location?.BomUrl), retry: true);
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

    private static WeatherLocation LoadLocation(string path)
    {
        try
        {
            return ReadLocation(File.ReadAllText(path)) ?? DefaultLocation;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return DefaultLocation;
        }
    }

    private static async Task<WeatherForecast> FetchForecast(WeatherLocation location)
    {
        var request = FormattableString.Invariant(
            $"https://api.open-meteo.com/v1/forecast?latitude={location.Latitude}&longitude={location.Longitude}&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto");
        return ReadForecast(await Http.GetStringAsync(request).ConfigureAwait(false));
    }

    internal static WeatherLocation? ReadLocation(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("name", out var name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() is not { } label ||
            !root.TryGetProperty("latitude", out var latitude) || latitude.ValueKind != JsonValueKind.Number ||
            !root.TryGetProperty("longitude", out var longitude) || longitude.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        string? bomUrl = null;
        if (root.TryGetProperty("bomUrl", out var bom) && bom.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(bom.GetString(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
            url.Host == "www.bom.gov.au")
        {
            bomUrl = url.AbsoluteUri;
        }
        return CreateLocation(label, latitude.GetDouble(), longitude.GetDouble(), bomUrl);
    }

    internal static WeatherLocation? CreateLocation(string name, double latitude, double longitude, string? bomUrl = null)
    {
        if (string.IsNullOrWhiteSpace(name) || !(latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180))
        {
            return null;
        }
        if (Math.Abs(latitude - DefaultLocation.Latitude) < 0.025 && Math.Abs(longitude - DefaultLocation.Longitude) < 0.025)
        {
            bomUrl ??= DefaultLocation.BomUrl;
        }
        return new(name.Trim(), latitude, longitude, bomUrl);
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
