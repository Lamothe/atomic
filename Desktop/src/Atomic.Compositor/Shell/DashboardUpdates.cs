using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Desktop.Compositor;

/// <summary>Checks package metadata and previews Flatpak updates.</summary>
internal sealed class DashboardUpdates(bool enabled = false)
{
    private readonly object _gate = new();
    private DateTimeOffset _refreshAfter;
    private volatile NotificationRecord[] _items = [];
    internal IReadOnlyList<NotificationRecord> Items => _items;
    internal Action? Dirty { get; set; }

    internal void Refresh()
    {
        if (!enabled)
        {
            return;
        }
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow < _refreshAfter)
            {
                return;
            }
            _refreshAfter = DateTimeOffset.UtcNow.AddMinutes(2);
        }
        _ = Task.Run(LoadAsync);
    }

    private async Task LoadAsync()
    {
        var rpm = QueryAsync("dnf5", ["-C", "check-upgrade", "--json"], updatesExitCode: 100);
        var flatpak = QueryAsync("/usr/bin/python3", ["-I", Path.Combine(AppContext.BaseDirectory, "atomic-flatpak-updates.py")], timeoutSeconds: 30);
        var output = await Task.WhenAll(rpm, flatpak);
        var packages = ParseDnf(output[0]);
        var apps = ParseFlatpak(output[1]).Distinct(StringComparer.Ordinal).ToArray();
        var now = DateTimeOffset.Now;
        var items = new List<NotificationRecord>();
        if (packages.Length != 0)
        {
            items.Add(new("Fedora", packages.Length == 1 ? "1 system update available" : $"{packages.Length} system updates available",
                Examples(packages), now));
        }
        if (output[1] is null)
        {
            items.Add(new("Flatpak", "Could not check app updates", "Open Software to check for updates", now));
        }
        else if (apps.Length != 0)
        {
            items.Add(new("Flatpak", apps.Length == 1 ? "1 app update available" : $"{apps.Length} app updates available",
                Examples(apps.Select(id => id.Split('.')[^1]).ToArray()), now));
        }
        _items = [.. items];
        Dirty?.Invoke();
    }

    private static async Task<string?> QueryAsync(string executable, string[] arguments, int? updatesExitCode = null, int timeoutSeconds = 4)
    {
        var launch = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        launch.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments) { launch.ArgumentList.Add(argument); }

        try
        {
            using var process = Process.Start(launch);
            if (process is null) { return null; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
                return process.ExitCode == 0 || process.ExitCode == updatesExitCode ? stdout.Result : null;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) { process.Kill(); }
                await process.WaitForExitAsync();
                return null;
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string[] ParseDnf(string? json)
    {
        if (json is null) { return []; }
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return []; }
            return document.RootElement.EnumerateObject()
                .Where(section => section.Value.ValueKind == JsonValueKind.Array)
                .SelectMany(section => section.Value.EnumerateArray())
                .Where(package => package.ValueKind == JsonValueKind.Object &&
                    package.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                .Select(package => package.GetProperty("name").GetString()!)
                .Where(name => name.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (JsonException) { return []; }
    }

    internal static IEnumerable<string> ParseFlatpak(string? output) => (output ?? "").Split('\n', StringSplitOptions.TrimEntries)
        .Where(id => id.Contains('.') && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'));

    private static string Examples(string[] names)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToArray();
        var sample = string.Join(", ", distinct.Take(3));
        return distinct.Length > 3 ? sample + "…" : sample;
    }
}
