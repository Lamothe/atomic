using Atomic.Home.Models;

namespace Atomic.Home.Services.Implementation;

public class HomeService(
    IDirigeraHub hub,
    ILogger<HomeService> logger) : IHomeService
{
    public async Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(CancellationToken ct = default)
    {
        var devices = await hub.GetDevicesAsync(ct);
        logger.LogDebug("Retrieved {Count} devices from Dirigera hub", devices.Count);
        return devices.Select(d => new DeviceDto
        {
            Id = d.Id,
            RelationId = d.RelationId,
            Name = d.Attributes.CustomName ?? d.Id,
            DeviceType = d.DeviceType,
            IsReachable = d.IsReachable,
            IsOn = d.Attributes.IsOn,
            LightStatus = IsLight(d) ? Map(d) : null,
            CurrentTemperature = d.Attributes.CurrentTemperature,
            CurrentHumidity = d.Attributes.CurrentHumidity,
            RoomName = d.Room?.Name,
            RemoteLinks = d.RemoteLinks,
        }).ToList();
    }

    public async Task<LightStatusDto> GetLightStatusAsync(string id, CancellationToken ct = default)
    {
        var device = await hub.GetDeviceAsync(id, ct);
        return Map(device);
    }

    public async Task<LightStatusDto> TurnOnAsync(string id, int? brightness = null, CancellationToken ct = default)
    {
        await SetLightPowerAsync(id, true, ct);

        if (brightness.HasValue)
        {
            await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
            {
                Attributes = new() { ["lightLevel"] = brightness.Value }
            }, ct);
        }

        return await ReadLightPowerAsync(id, true, ct);
    }

    public async Task<LightStatusDto> TurnOffAsync(string id, CancellationToken ct = default)
    {
        await SetLightPowerAsync(id, false, ct);
        return await ReadLightPowerAsync(id, false, ct);
    }

    public async Task<LightStatusDto> ToggleAsync(string id, CancellationToken ct = default)
    {
        var device = await hub.GetDeviceAsync(id, ct);
        var turnOn = device.Attributes.IsOn != true;
        await SetLightPowerAsync(id, turnOn, ct);
        return await ReadLightPowerAsync(id, turnOn, ct);
    }

    private Task SetLightPowerAsync(string id, bool isOn, CancellationToken ct) =>
        hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new() { ["isOn"] = isOn }
        }, ct);

    private async Task<LightStatusDto> ReadLightPowerAsync(string id, bool isOn, CancellationToken ct)
    {
        // The hub can acknowledge the write before it reports the new state.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);

            var device = await hub.GetDeviceAsync(id, ct);
            if (device.Attributes.IsOn == isOn)
                return Map(device);
        }

        throw new InvalidOperationException("The hub did not confirm the light's power state.");
    }

    public async Task<LightStatusDto> DimAsync(string id, int brightness, CancellationToken ct = default)
    {
        await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new() { ["lightLevel"] = brightness }
        }, ct);
        var device = await hub.GetDeviceAsync(id, ct);
        return Map(device);
    }

    public async Task<LightStatusDto> SetColorTemperatureAsync(string id, int kelvin, CancellationToken ct = default)
    {
        await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new() { ["colorTemperature"] = kelvin }
        }, ct);
        var device = await hub.GetDeviceAsync(id, ct);
        return Map(device);
    }

    public async Task<LightStatusDto> SetColorAsync(string id, int r, int g, int b, CancellationToken ct = default)
    {
        var (h, s, _) = RgbToHsl(r, g, b);
        await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new()
            {
                ["colorHue"] = h,
                ["colorSaturation"] = s,
            }
        }, ct);
        var device = await hub.GetDeviceAsync(id, ct);
        return Map(device);
    }

    public async Task<OutletStatusDto> ToggleOutletAsync(string id, CancellationToken ct = default)
    {
        var device = await hub.GetDeviceAsync(id, ct);
        var isOn = device.Attributes.IsOn == true;
        await hub.PatchDeviceAsync(id, new DirigeraPatchOperation
        {
            Attributes = new() { ["isOn"] = !isOn }
        }, ct);
        device = await hub.GetDeviceAsync(id, ct);
        return new OutletStatusDto
        {
            DeviceId = device.Id,
            Name = device.Attributes.CustomName ?? device.Id,
            IsOn = device.Attributes.IsOn == true,
            IsReachable = device.IsReachable,
        };
    }

    private static bool IsLight(DirigeraDevice d) =>
        string.Equals(d.DeviceType, "light", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(d.DeviceType, "bulb", StringComparison.OrdinalIgnoreCase);

    private static LightStatusDto Map(DirigeraDevice d) => new()
    {
        DeviceId = d.Id,
        Name = d.Attributes.CustomName ?? d.Id,
        IsOn = d.Attributes.IsOn == true,
        Brightness = d.Attributes.LightLevel,
        ColorTemperature = d.Attributes.ColorTemperature,
        Hue = d.Attributes.ColorHue,
        Saturation = d.Attributes.ColorSaturation,
        IsReachable = d.IsReachable,
    };

    private static (double Hue, double Saturation, double Lightness) RgbToHsl(int r, int g, int b)
    {
        var rf = r / 255.0;
        var gf = g / 255.0;
        var bf = b / 255.0;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var l = (max + min) / 2.0;

        if (max == min) return (0, 0, l * 100);

        var d = max - min;
        var s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h;
        if (max == rf) h = ((gf - bf) / d + (gf < bf ? 6 : 0)) / 6.0;
        else if (max == gf) h = ((bf - rf) / d + 2) / 6.0;
        else h = ((rf - gf) / d + 4) / 6.0;

        return (h * 360, s * 100, l * 100);
    }
}
