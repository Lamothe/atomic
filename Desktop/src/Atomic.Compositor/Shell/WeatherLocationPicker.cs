using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Atomic.Desktop.Compositor;

internal static class WeatherLocationPicker
{
    private const string UseDefault = "Use Amaroo";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static int _editing;

    internal static async Task EditAsync(DashboardInputContext input)
    {
        if (Interlocked.Exchange(ref _editing, 1) != 0) return;

        var shell = input.Shell;
        try
        {
            var display = shell.SocketName ?? throw new InvalidOperationException("The ATOMIC display is unavailable.");
            // The picker is a normal window so the taskbar’s on-screen keyboard works with it.
            input.Close();
            if (await PickAsync(display).ConfigureAwait(false) is { } location)
            {
                _ = shell.Dashboard.Weather.SaveLocationAsync(location);
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            shell.Notifications.Show(default, "ATOMIC", "Could not change weather location", error.Message, 6000, showInDashboard: true);
        }
        finally
        {
            Volatile.Write(ref _editing, 0);
        }
    }

    private static async Task<WeatherLocation?> PickAsync(string display)
    {
        var prompt = "Enter a suburb or city to search for.";
        var query = "";
        while (true)
        {
            var entry = await DialogAsync(display, ["--entry", "--text=" + prompt, "--entry-text=" + query,
                "--ok-label=Search", "--extra-button=" + UseDefault]).ConfigureAwait(false);
            if (entry == (1, UseDefault)) return DashboardWeather.DefaultLocation;
            if (entry.ExitCode != 0) return null;

            query = entry.Text;
            if (query.Length is < 2 or > 100)
            {
                prompt = "Enter a place name between 2 and 100 characters.";
                continue;
            }

            var url = "https://geocoding-api.open-meteo.com/v1/search?count=8&language=en&name=" + Uri.EscapeDataString(query);
            var places = ReadPlaces(await Http.GetStringAsync(url).ConfigureAwait(false));
            if (places.Length == 0)
            {
                prompt = "No matching places. Try a different suburb or city.";
                continue;
            }

            string[] rows = places.SelectMany((place, index) => new[] { index.ToString(CultureInfo.InvariantCulture), place.Name }).ToArray();
            var selection = await DialogAsync(display, ["--list", "--height=360", "--text=Choose your weather location.",
                "--column=ID", "--column=Place", "--hide-column=1", "--print-column=1", "--ok-label=Save", "--", .. rows]).ConfigureAwait(false);
            return selection.ExitCode == 0 && int.TryParse(selection.Text, CultureInfo.InvariantCulture, out var index) &&
                index >= 0 && index < places.Length ? places[index] : null;
        }
    }

    private static async Task<(int ExitCode, string Text)> DialogAsync(string display, string[] arguments)
    {
        var start = AppLaunch.CreateStartInfo(["/usr/bin/zenity", "--title=Weather location", "--width=450", .. arguments], display);
        start.Environment["GDK_BACKEND"] = "wayland";
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not open the weather location picker.");
        var text = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode is not (0 or 1))
        {
            throw new InvalidOperationException("Could not open the weather location picker.");
        }
        return (process.ExitCode, text.Trim());
    }

    internal static WeatherLocation[] ReadPlaces(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array) return [];

        var places = new List<WeatherLocation>();
        foreach (var result in results.EnumerateArray())
        {
            if (result.ValueKind != JsonValueKind.Object || Text(result, "name") is not { Length: > 0 } name ||
                !Coordinate(result, "latitude", out var latitude) || !Coordinate(result, "longitude", out var longitude)) continue;

            var label = string.Join(", ", new[] { name, Text(result, "admin2"), Text(result, "admin1"), Text(result, "country") }
                .Where(part => !string.IsNullOrEmpty(part)).Distinct(StringComparer.OrdinalIgnoreCase));
            if (DashboardWeather.CreateLocation(label, latitude, longitude) is { } place) places.Add(place);
        }
        return [.. places];

        static string? Text(JsonElement result, string key) =>
            result.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

        static bool Coordinate(JsonElement result, string key, out double coordinate)
        {
            coordinate = 0;
            return result.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out coordinate);
        }
    }
}
