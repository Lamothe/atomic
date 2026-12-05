using System.Security.Cryptography;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed partial class SeatState
{
    private const int ActivationLifetimeMs = 5000;
    private const int MaxActivationEntries = 64;
    private readonly Queue<(ClientSession Session, uint Serial, long Time)> _activationInput = new();
    private readonly Dictionary<string, long> _activationTokens = new(StringComparer.Ordinal);

    // Called under the seat gate. A pointer event over an unfocused window
    // must not let that client redirect keyboard focus.
    private void RememberActivationInput(ClientSession session, SurfaceHandler surface, uint serial)
    {
        if (_keyboardFocus is not { } focus || RootWindow(focus) != RootWindow(surface.MainSurface))
        {
            return;
        }

        _activationInput.Enqueue((session, serial, Environment.TickCount64));
        if (_activationInput.Count > MaxActivationEntries)
        {
            _activationInput.Dequeue();
        }
    }

    private void ClearActivation()
    {
        _activationInput.Clear();
        _activationTokens.Clear();
    }

    internal string IssueActivationToken(ClientSession session, uint serial, SurfaceHandler? source)
    {
        // The protocol sends done even for denied requests. Only remember
        // tokens backed by recent input delivered to the requesting client.
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        lock (_gate)
        {
            var now = Environment.TickCount64;
            var input = _activationInput.FirstOrDefault(entry => entry.Session == session && entry.Serial == serial);
            if (input.Session is null || now - input.Time >= ActivationLifetimeMs ||
                _keyboardFocus is not { } focus ||
                (source is not null && (source.Gone || RootWindow(source.MainSurface) != RootWindow(focus))))
            {
                return token;
            }

            foreach (var expired in _activationTokens.Where(entry => entry.Value <= now).ToArray())
            {
                _activationTokens.Remove(expired.Key);
            }
            if (_activationTokens.Count < MaxActivationEntries)
            {
                _activationTokens.Add(token, input.Time + ActivationLifetimeMs);
            }
        }
        return token;
    }

    internal bool TakeActivationToken(string token)
    {
        lock (_gate)
        {
            return _activationTokens.Remove(token, out var expires) && Environment.TickCount64 < expires;
        }
    }
}
