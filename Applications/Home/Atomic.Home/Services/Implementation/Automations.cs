using Atomic.Scheduling;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atomic.Home.Services;

namespace Atomic.Home.Services.Implementation;

public sealed record AutomationAction(string DeviceId, string Kind, int? Brightness, int? Kelvin = null, string? Color = null);
public sealed record AutomationRule(Guid Id, string Name, bool Enabled, string Trigger, string? Time, int[]? Days, string? Path, string? Interface, string? Member, AutomationAction[] Actions);

public sealed class AutomationStore
{
    private readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "atomic-home", "automations.json");
    private readonly object gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public AutomationRule[] Read() { lock (gate) return File.Exists(path) ? JsonSerializer.Deserialize<AutomationRule[]>(File.ReadAllText(path), Json) ?? [] : []; }
    public void Save(AutomationRule[] rules)
    {
        foreach (var r in rules)
        {
            if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name) || r.Actions is not { Length: > 0 } || r.Actions.Any(a => string.IsNullOrWhiteSpace(a.DeviceId) || a.Kind is not ("on" or "off" or "dim" or "temperature" or "color" or "toggleOutlet" or "outletOn" or "outletOff") || a.Brightness is < 1 or > 100 || (a.Kind == "dim" && a.Brightness is null) || (a.Kind == "off" && a.Brightness is not null) || (a.Kind == "temperature" && a.Kelvin is not (>= 2200 and <= 4000)) || (a.Kind == "color" && (a.Color is null || !Regex.IsMatch(a.Color, "^#[0-9a-fA-F]{6}$"))))) throw new ArgumentException("Provide a name and valid actions; brightness must be 1–100.");
            if (r.Trigger == "time") { if ((r.Time is not null || r.Days is not null) && (!TimeOnly.TryParseExact(r.Time, "HH:mm", out _) || r.Days is not { Length: > 0 } || r.Days.Any(d => d is < 0 or > 6) || r.Days.Distinct().Count() != r.Days.Length)) throw new ArgumentException("The saved legacy schedule is invalid."); }
            else if (r.Trigger == "dbus") { if (string.IsNullOrWhiteSpace(r.Path) || !r.Path.StartsWith('/') || string.IsNullOrWhiteSpace(r.Interface) || string.IsNullOrWhiteSpace(r.Member)) throw new ArgumentException("Provide a D-Bus path, interface and member."); }
            else throw new ArgumentException("Unknown trigger.");
        }
        if (rules.Select(r => r.Id).Distinct().Count() != rules.Length) throw new ArgumentException("Duplicate automation ID.");
        lock (gate) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); var tmp = path + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(rules, Json)); File.Move(tmp, path, true); }
    }
}

public sealed partial class AutomationEngine(AutomationStore store, AutomationActions actions, ILogger<AutomationEngine> logger) : BackgroundService
{
    private readonly SemaphoreSlim execution = new(1, 1);
    private readonly Dictionary<Guid, string> status = new();
    private readonly object statusGate = new();
    public Dictionary<Guid, string> Status() { lock (statusGate) return new(status); }
    protected override Task ExecuteAsync(CancellationToken ct) => Bus(ct);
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
                var outcome = await actions.Run(rule, ct);
                var result = $"{DateTime.Now:g}: {outcome.Summary}";
                lock (statusGate) status[rule.Id] = result;
                logger.LogWarning("Automation {Name}: {Result}", rule.Name, result);
            }
            finally { execution.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { logger.LogError(e, "Automation {Name} failed", rule.Name); }
    }
}
