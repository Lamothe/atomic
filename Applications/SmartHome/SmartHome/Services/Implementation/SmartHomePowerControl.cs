using System.Net;
using Atomic.SmartHome.Models;

namespace Atomic.SmartHome.Services.Implementation;

public sealed class SmartHomePowerControl(IDirigeraHub hub) : IPowerControl
{
    public async Task<IReadOnlyList<PowerDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        if (!hub.IsPaired)
        {
            return [];
        }
        var devices = await hub.GetDevicesAsync(ct);
        return devices.Where(IsPowerOutlet).Select(Map).ToArray();
    }

    public async Task<PowerDevice> SetPowerAsync(string id, bool isOn, CancellationToken ct = default)
    {
        if (!hub.IsPaired)
        {
            throw new InvalidOperationException("Power hub is unavailable.");
        }
        var device = await ReadOutletAsync(id, ct);
        if (!device.IsReachable)
        {
            throw new InvalidOperationException("Power device is unreachable.");
        }
        await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new() { ["isOn"] = isOn }
        }, ct);
        device = await ReadOutletAsync(id, ct);
        if (!device.IsReachable || device.Attributes.IsOn != isOn)
        {
            throw new InvalidOperationException("Power state could not be verified.");
        }
        return Map(device);
    }

    private async Task<DirigeraDevice> ReadOutletAsync(string id, CancellationToken ct)
    {
        DirigeraDevice device;
        try
        {
            device = await hub.GetDeviceAsync(id, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new KeyNotFoundException("Power device was not found.");
        }
        if (!string.Equals(device.Id, id, StringComparison.Ordinal) || !IsPowerOutlet(device))
        {
            throw new KeyNotFoundException("Power device was not found.");
        }
        return device;
    }

    // Dirigera's deviceType (not its transport 'type') identifies outlets.
    private static bool IsPowerOutlet(DirigeraDevice device) =>
        device.DeviceType == "outlet" && device.Attributes.IsOn.HasValue;

    private static PowerDevice Map(DirigeraDevice device) =>
        new(device.Id, device.Attributes.CustomName ?? device.Id, device.IsReachable, device.Attributes.IsOn);
}
