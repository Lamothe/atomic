using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atomic.SmartHome.Services;

namespace Atomic.SmartHome.Services.Implementation;

public sealed record AutomationAction(string DeviceId, string Kind, int? Brightness, int? Kelvin = null, string? Color = null, string? Message = null);
public sealed record AutomationRule(Guid Id, string Name, bool Enabled, string Trigger, string? Time, int[]? Days, string? Path, string? Interface, string? Member, AutomationAction[] Actions);

public sealed class AutomationStore
{
    private readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "smart-home", "automations.json");
    private readonly object gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public AutomationRule[] Read() { lock (gate) return File.Exists(path) ? JsonSerializer.Deserialize<AutomationRule[]>(File.ReadAllText(path), Json) ?? [] : []; }
    public void Save(AutomationRule[] rules)
    {
        foreach (var r in rules)
        {
            if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name) || r.Actions is not { Length: > 0 } || r.Actions.Any(a => (a.Kind != "announce" && string.IsNullOrWhiteSpace(a.DeviceId)) || a.Kind is not ("on" or "off" or "dim" or "temperature" or "color" or "toggleOutlet" or "outletOn" or "outletOff" or "announce") || a.Brightness is < 1 or > 100 || (a.Kind == "dim" && a.Brightness is null) || (a.Kind == "off" && a.Brightness is not null) || (a.Kind == "temperature" && a.Kelvin is not (>= 2200 and <= 4000)) || (a.Kind == "color" && (a.Color is null || !Regex.IsMatch(a.Color, "^#[0-9a-fA-F]{6}$"))) || (a.Kind == "announce" && string.IsNullOrWhiteSpace(a.Message)))) throw new ArgumentException("Provide a name and valid actions; brightness must be 1–100.");
            if (r.Trigger == "time") { if (!TimeOnly.TryParseExact(r.Time, "HH:mm", out _) || r.Days is not { Length: > 0 } || r.Days.Any(d => d is < 0 or > 6)) throw new ArgumentException("Choose a time and at least one day."); }
            else if (r.Trigger == "dbus") { if (string.IsNullOrWhiteSpace(r.Path) || !r.Path.StartsWith('/') || string.IsNullOrWhiteSpace(r.Interface) || string.IsNullOrWhiteSpace(r.Member)) throw new ArgumentException("Provide a D-Bus path, interface and member."); }
            else throw new ArgumentException("Unknown trigger.");
        }
        if (rules.Select(r => r.Id).Distinct().Count() != rules.Length) throw new ArgumentException("Duplicate automation ID.");
        lock (gate) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); var tmp = path + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(rules, Json)); File.Move(tmp, path, true); }
    }
}

public sealed partial class AutomationEngine(AutomationStore store, ISmartHomeService home, IPowerControl power, ICastService cast, ILogger<AutomationEngine> logger) : BackgroundService
{
    private readonly SemaphoreSlim execution = new(1, 1);
    private readonly Dictionary<Guid, string> lastRun = new();
    private readonly Dictionary<Guid, string> status = new();
    private readonly object statusGate = new();
    public Dictionary<Guid, string> Status() { lock (statusGate) return new(status); }
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(Clock(ct), Bus(ct));
    private async Task Clock(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.Now;
                foreach (var r in store.Read().Where(r => r.Enabled && r.Trigger == "time" && r.Time == now.ToString("HH:mm") && r.Days!.Contains((int)now.DayOfWeek)))
                {
                    var minute = now.ToString("yyyy-MM-dd HH:mm");
                    if (!lastRun.TryGetValue(r.Id, out var previous) || previous != minute) { lastRun[r.Id] = minute; _ = Run(r, ct); }
                }
            }
            catch (Exception e) { logger.LogWarning(e, "Could not check schedules"); }
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }
    [GeneratedRegex(@"path=(?<path>[^;]+); interface=(?<interface>[^;]+); member=(?<member>\S+)")]
    private static partial Regex SignalPattern();
    private async Task Bus(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var p = new Process { StartInfo = new ProcessStartInfo("dbus-monitor") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "--session", "type='signal'" } } };
                p.Start();
                var drain = p.StandardError.ReadToEndAsync(ct);
                using var registration = ct.Register(() => { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } });
                string? line;
                while ((line = await p.StandardOutput.ReadLineAsync(ct)) != null)
                {
                    if (!line.StartsWith("signal ")) continue;
                    var m = SignalPattern().Match(line);
                    if (!m.Success) continue;
                    foreach (var rule in store.Read().Where(r => r.Enabled && r.Trigger == "dbus" && r.Path == m.Groups["path"].Value && r.Interface == m.Groups["interface"].Value && r.Member == m.Groups["member"].Value)) _ = Run(rule, ct);
                }
                await p.WaitForExitAsync(ct);
                logger.LogWarning("D-Bus listener stopped: {Error}", await drain);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogWarning(e, "D-Bus listener failed"); }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }
    private async Task Run(AutomationRule rule, CancellationToken ct)
    {
        try
        {
            await execution.WaitAsync(ct);
            try
            {
                var failures = new List<string>();
                foreach (var action in rule.Actions)
                {
                    try
                    {
                        switch (action.Kind) { case "on": await home.TurnOnAsync(action.DeviceId, action.Brightness, ct); break; case "off": await home.TurnOffAsync(action.DeviceId, ct); break; case "dim": await home.DimAsync(action.DeviceId, action.Brightness!.Value, ct); break; case "temperature": await home.SetColorTemperatureAsync(action.DeviceId, action.Kelvin!.Value, ct); break; case "color": var color = action.Color!; await home.SetColorAsync(action.DeviceId, Convert.ToInt32(color[1..3], 16), Convert.ToInt32(color[3..5], 16), Convert.ToInt32(color[5..7], 16), ct); break; case "toggleOutlet": await home.ToggleOutletAsync(action.DeviceId, ct); break; case "outletOn": await power.SetPowerAsync(action.DeviceId, true, ct); break; case "outletOff": await power.SetPowerAsync(action.DeviceId, false, ct); break; case "announce": await cast.AnnounceAsync(action.Message!, null, ct); break; }
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { failures.Add($"{action.DeviceId}: {e.Message}"); }
                }
                var result = $"{DateTime.Now:g}: " + (failures.Count == 0 ? "Succeeded" : string.Join("; ", failures));
                lock (statusGate) status[rule.Id] = result;
                logger.LogWarning("Automation {Name}: {Result}", rule.Name, result);
            }
            finally { execution.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { logger.LogError(e, "Automation {Name} failed", rule.Name); }
    }
}
