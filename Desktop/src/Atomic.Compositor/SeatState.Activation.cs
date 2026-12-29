using System.Security.Cryptography;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed partial class SeatState
{
    private const int ActivationLifetimeMs = 5000;
    private const int MaxActivationEntries = 64;
    private readonly Queue<(ClientSession Session, uint Serial, long Time, SurfaceHandler Window)> _activationInput = new();
    private readonly Dictionary<string, long> _activationTokens = new(StringComparer.Ordinal);

    // Called under the seat gate. A pointer event over an unfocused window
    // must not let that client redirect keyboard focus.
    private void RememberActivationInput(ClientSession session, SurfaceHandler surface, uint serial)
    {
        var window = RootWindow(surface.MainSurface);
        if (_keyboardFocus is not { } focus || RootWindow(focus) != window)
        {
            return;
        }

        _activationInput.Enqueue((session, serial, Environment.TickCount64, window));
        if (_activationInput.Count > MaxActivationEntries)
        {
            _activationInput.Dequeue();
        }
    }

    internal bool CanShowWindowMenu(SurfaceHandler window, ClientSession session, uint serial)
    {
        lock (_gate)
        {
            if (_dragButton is not null || _dialogDrag is not null || _activeConstraint is not null ||
                _keyboardFocus is not { } focus || RootWindow(focus) != window)
            {
                return false;
            }

            var now = Environment.TickCount64;
            return _activationInput.Any(input => input.Session == session && input.Serial == serial &&
                input.Window == window && now - input.Time < ActivationLifetimeMs);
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
