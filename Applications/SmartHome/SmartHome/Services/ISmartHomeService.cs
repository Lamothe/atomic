using Atomic.SmartHome.Models;

namespace Atomic.SmartHome.Services;

public interface ISmartHomeService
{
    Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(CancellationToken ct = default);
    Task<LightStatusDto> GetLightStatusAsync(string id, CancellationToken ct = default);
    Task<LightStatusDto> TurnOnAsync(string id, int? brightness = null, CancellationToken ct = default);
    Task<LightStatusDto> TurnOffAsync(string id, CancellationToken ct = default);
    Task<LightStatusDto> ToggleAsync(string id, CancellationToken ct = default);
    Task<LightStatusDto> DimAsync(string id, int brightness, CancellationToken ct = default);
    Task<LightStatusDto> SetColorTemperatureAsync(string id, int kelvin, CancellationToken ct = default);
    Task<LightStatusDto> SetColorAsync(string id, int r, int g, int b, CancellationToken ct = default);
    Task<OutletStatusDto> ToggleOutletAsync(string id, CancellationToken ct = default);
}
