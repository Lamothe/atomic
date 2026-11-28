using Atomic.SmartHome.Models;

namespace Atomic.SmartHome.Services;

public interface ICastService
{
    Task<string> AnnounceAsync(string message, string? voice = null, CancellationToken ct = default);
    byte[]? GetAnnouncement(string id);
    IReadOnlyList<VoiceDto> GetVoices();
}