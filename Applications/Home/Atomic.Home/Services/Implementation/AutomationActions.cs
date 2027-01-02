using Atomic.Home.Services;
using Atomic.Scheduling;

namespace Atomic.Home.Services.Implementation;

public sealed class AutomationActions(IHomeService home, IPowerControl power)
{
    internal async Task<JobResult> Run(AutomationRule rule, CancellationToken ct)
    {
        // Serialize the independent Scheduler process and the resident event listener.
        var state = SchedulerJobs.UserDirectory("XDG_RUNTIME_DIR", ".local/state", "atomic-home");
        FileStream? lease = null;
        while (lease is null)
        {
            ct.ThrowIfCancellationRequested();
            lease = SchedulerJobs.TryLease(state, "automation.lock");
            if (lease is null) await Task.Delay(250, ct);
        }
        using (lease)
        {
            var details = new List<string>();
            var successes = 0;
            foreach (var action in rule.Actions)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    switch (action.Kind)
                    {
                        case "on": await home.TurnOnAsync(action.DeviceId, action.Brightness, ct); break;
                        case "off": await home.TurnOffAsync(action.DeviceId, ct); break;
                        case "dim": await home.DimAsync(action.DeviceId, action.Brightness!.Value, ct); break;
                        case "temperature": await home.SetColorTemperatureAsync(action.DeviceId, action.Kelvin!.Value, ct); break;
                        case "color": var color = action.Color!; await home.SetColorAsync(action.DeviceId, Convert.ToInt32(color[1..3], 16), Convert.ToInt32(color[3..5], 16), Convert.ToInt32(color[5..7], 16), ct); break;
                        case "toggleOutlet": await home.ToggleOutletAsync(action.DeviceId, ct); break;
                        case "outletOn": await power.SetPowerAsync(action.DeviceId, true, ct); break;
                        case "outletOff": await power.SetPowerAsync(action.DeviceId, false, ct); break;
                    }
                    successes++;
                    details.Add($"{action.Kind} · {action.DeviceId}: succeeded");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                { details.Add($"{action.Kind} · {action.DeviceId}: {e.Message}"); }
            }
            return new(successes == rule.Actions.Length ? "Succeeded" : successes == 0 ? "Failed" : "Partially succeeded",
                $"{successes} of {rule.Actions.Length} actions succeeded.", [.. details]);
        }
    }
}
