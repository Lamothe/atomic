namespace Atomic.SmartHome.Services;

public sealed record PowerDevice(string Id, string Name, bool IsReachable, bool? IsOn);

public interface IPowerControl
{
    Task<IReadOnlyList<PowerDevice>> GetDevicesAsync(CancellationToken ct = default);
    Task<PowerDevice> SetPowerAsync(string id, bool isOn, CancellationToken ct = default);
}
