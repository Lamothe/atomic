using System.Globalization;
using System.Text.Json;

namespace Atomic.AudioStudio.Backend;

internal sealed record CapturePort(string Name, string Label);
internal sealed record CaptureInput(string Name, string Label, string? ActivePort, CapturePort[] Ports, int? Percent);
internal sealed record CaptureMixerState(string DefaultSource, CaptureInput[] Inputs);
internal sealed record CaptureRoute(string Source, string? Port, bool MakeDefault);
internal sealed record CaptureGain(string Source, int Percent);

internal static class CaptureMixer
{
    public static async Task<CaptureMixerState> ReadAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new CaptureException("System input gain is available on Linux.");
        var list = await CommandAsync(ct, "--format=json", "list", "sources");
        var defaultSource = (await CommandAsync(ct, "get-default-source")).Trim();
        return new CaptureMixerState(defaultSource, ParseInputs(list));
    }

    public static async Task SetRouteAsync(CaptureRoute route, CancellationToken ct)
    {
        var state = await ReadAsync(ct);
        var input = Find(state, route.Source);
        if (route.Port is not null && route.Port != input.ActivePort)
        {
            if (!input.Ports.Any(port => port.Name == route.Port))
                throw new CaptureException("The selected input port is unavailable.");
            await CommandAsync(ct, "set-source-port", input.Name, route.Port);
        }
        if (route.MakeDefault && state.DefaultSource != input.Name)
            await CommandAsync(ct, "set-default-source", input.Name);
    }

    public static async Task SetGainAsync(CaptureGain gain, CancellationToken ct)
    {
        var input = Find(await ReadAsync(ct), gain.Source);
        if (gain.Percent is < 0 or > 100 || input.Percent is null)
            throw new CaptureException("This input does not have an adjustable capture level in that range.");
        await CommandAsync(ct, "set-source-volume", input.Name, gain.Percent.ToString(CultureInfo.InvariantCulture) + "%");
    }

    private static CaptureInput Find(CaptureMixerState state, string name) =>
        state.Inputs.FirstOrDefault(input => input.Name == name)
            ?? throw new CaptureException("The selected system input is unavailable. Refresh the input list.");

    private static CaptureInput[] ParseInputs(string json)
    {
        using var document = JsonDocument.Parse(json);
        var inputs = new List<CaptureInput>();
        foreach (var source in document.RootElement.EnumerateArray())
        {
            var name = Text(source, "name");
            if (string.IsNullOrEmpty(name) || name.EndsWith(".monitor", StringComparison.Ordinal)) continue;

            var ports = new List<CapturePort>();
            if (source.TryGetProperty("ports", out var listed) && listed.ValueKind == JsonValueKind.Array)
            {
                foreach (var port in listed.EnumerateArray())
                {
                    if (Text(port, "name") is { } portName)
                        ports.Add(new CapturePort(portName, Text(port, "description") ?? portName));
                }
            }
            int? percent = null;
            if (source.TryGetProperty("volume", out var volume) && volume.ValueKind == JsonValueKind.Object)
            {
                foreach (var channel in volume.EnumerateObject())
                {
                    var value = Text(channel.Value, "value_percent")?.TrimEnd('%', ' ');
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        percent = Math.Max(percent ?? 0, parsed);
                }
            }
            inputs.Add(new CaptureInput(name, Text(source, "description") ?? name, Text(source, "active_port"),
                [.. ports], percent));
        }
        return [.. inputs.OrderBy(input => input.Label, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static async Task<string> CommandAsync(CancellationToken ct, params string[] arguments)
    {
        using var process = NativeCapture.Launch("pactl", arguments);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var diagnostic = (await errors).Trim();
            if (process.ExitCode != 0)
                throw new CaptureException(diagnostic.Length == 0 ? "Could not access the system audio mixer." : diagnostic);
            return await output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CaptureException("The system audio mixer did not respond.");
        }
        finally { NativeCapture.Kill(process); }
    }
}
