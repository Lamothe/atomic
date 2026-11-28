using Atomic.SmartHome.Models;

namespace Atomic.SmartHome.Services;

public interface IDirigeraHub
{
    bool IsPaired { get; }
    Task<bool> ValidateTokenAsync(CancellationToken ct = default);
    Task<string> StartPairingAsync(CancellationToken ct = default);
    Task<bool> CompletePairingAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DirigeraDevice>> GetDevicesAsync(CancellationToken ct = default);
    Task<DirigeraDevice> GetDeviceAsync(string id, CancellationToken ct = default);
    Task PatchDeviceAsync(string id, DirigeraPatchOperation operation, CancellationToken ct = default);
    IAsyncEnumerable<DirigeraEvent> ListenAsync(CancellationToken ct = default);
}
