namespace Atomic.Desktop.Compositor;

internal readonly record struct NotificationKey(uint Number, string? AppId = null, string? Token = null);
internal sealed record NotificationRecord(string App, string Title, string Body, DateTimeOffset Time);
internal readonly record struct NotificationSource(string? AppId, int ProcessId);

internal enum NotificationCloseReason : uint
{
    Expired = 1,
    Dismissed = 2,
    Closed = 3,
    ReplacedInStack = 4,
}

/// <summary>The transient notification banners for one output.</summary>
internal sealed class NotificationStack
{
    private const int MaxVisible = 3;
    private const int DefaultTimeout = 5000;
    private const int CardHeight = 88;
    private const int CardGap = 8;

    private readonly object _gate = new();
    private readonly List<Toast> _toasts = [];
    private readonly List<(NotificationKey Key, NotificationRecord Record)> _history = [];
    private uint _nextId;

    internal Action? Dirty { get; set; }
    internal Action<uint, NotificationCloseReason>? Closed { get; set; }

    internal bool HasVisible
    {
        get { lock (_gate) { return _toasts.Count != 0; } }
    }

    internal NotificationKey Show(NotificationKey key, string app, string title, string body, int timeout,
        bool showInDashboard = false, NotificationSource? source = null, Action<uint>? defaultAction = null)
    {
        var notification = new Toast(key, Clean(app, 80), Clean(title, 240), Clean(body, 512),
            timeout == 0 ? long.MaxValue : Environment.TickCount64 + (timeout < 0 ? DefaultTimeout : timeout),
            showInDashboard, source, defaultAction);
        Toast? overflow = null;
        lock (_gate)
        {
            var index = _toasts.FindIndex(toast => toast.Key == key);
            if (index >= 0)
            {
                _toasts[index] = notification;
            }
            else
            {
                if (key.AppId is null)
                {
                    do
                    {
                        key = new NotificationKey(++_nextId);
                    }
                    while (key.Number == 0 || _toasts.Exists(toast => toast.Key == key));
                    notification = notification with { Key = key };
                }

                if (_toasts.Count == MaxVisible)
                {
                    overflow = _toasts[^1];
                    _toasts.RemoveAt(_toasts.Count - 1);
                }
                _toasts.Insert(0, notification);
            }
            _history.RemoveAll(entry => entry.Key == key);
            _history.Insert(0, (key, new(notification.App, notification.Title, notification.Body, DateTimeOffset.Now)));
            if (_history.Count > 32)
            {
                _history.RemoveAt(_history.Count - 1);
            }
        }

        if (overflow is not null)
        {
            NotifyClosed(overflow, NotificationCloseReason.ReplacedInStack);
        }
        Dirty?.Invoke();
        return key;
    }

    internal NotificationRecord[] Recent()
    {
        lock (_gate)
        {
            return [.. _history.Select(entry => entry.Record)];
        }
    }

    internal bool Close(NotificationKey key)
    {
        Toast removed;
        lock (_gate)
        {
            var index = _toasts.FindIndex(toast => toast.Key == key);
            if (index < 0)
            {
                return false;
            }

            removed = _toasts[index];
            _toasts.RemoveAt(index);
        }
        NotifyClosed(removed, NotificationCloseReason.Closed);
        Dirty?.Invoke();
        return true;
    }

    internal void Expire()
    {
        List<Toast>? expired = null;
        var now = Environment.TickCount64;
        lock (_gate)
        {
            for (var index = _toasts.Count - 1; index >= 0; index--)
            {
                if (_toasts[index].Deadline <= now)
                {
                    (expired ??= []).Add(_toasts[index]);
                    _toasts.RemoveAt(index);
                }
            }
        }

        if (expired is not null)
        {
            foreach (var toast in expired)
            {
                NotifyClosed(toast, NotificationCloseReason.Expired);
            }
            Dirty?.Invoke();
        }
    }

    internal bool Hit(int width, int x, int y, bool inDashboard = false)
    {
        lock (_gate)
        {
            return FindCard(width, x, y, inDashboard, out _) >= 0;
        }
    }

    internal bool Click(int width, int x, int y, bool inDashboard, out NotificationSource? source)
    {
        source = null;
        Toast toast;
        Rect card;
        lock (_gate)
        {
            var index = FindCard(width, x, y, inDashboard, out card);
            if (index < 0)
            {
                return false;
            }
            toast = _toasts[index];
            _toasts.RemoveAt(index);
        }

        var dismissButton = new Rect(card.X + card.W - 36, card.Y, 36, 34);
        if (!dismissButton.Contains(x, y))
        {
            source = toast.Source;
            toast.DefaultAction?.Invoke(toast.Key.Number);
        }
        NotifyClosed(toast, NotificationCloseReason.Dismissed);
        Dirty?.Invoke();
        return true;
    }

    private int FindCard(int width, int x, int y, bool inDashboard, out Rect card)
    {
        var visibleIndex = 0;
        card = default;
        for (var index = 0; index < _toasts.Count; index++)
        {
            if (inDashboard && !_toasts[index].ShowInDashboard)
            {
                continue;
            }
            card = Card(width, visibleIndex++);
            if (card.Contains(x, y))
            {
                return index;
            }
        }
        return -1;
    }

    internal void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage,
        bool inDashboard = false)
    {
        Toast[] visible;
        lock (_gate)
        {
            if (_toasts.Count == 0)
            {
                return;
            }
            visible = inDashboard ? [.. _toasts.Where(toast => toast.ShowInDashboard)] : _toasts.ToArray();
        }

        for (var index = 0; index < visible.Length; index++)
        {
            var card = Card(width / scale, index);
            var physical = card.Scaled(scale);
            if (!damage.Intersects(new DamageRect(physical.X, physical.Y, physical.W, physical.H)))
            {
                continue;
            }

            Chrome.FillRoundedRect(pixels, width, height, stride, card, 16, 0xFF42424A, scale);
            Chrome.FillRoundedRect(pixels, width, height, stride,
                new Rect(card.X + 1, card.Y + 1, card.W - 2, card.H - 2), 15, 0xFF222226, scale);
            var toast = visible[index];
            var textWidth = card.W - 48;
            var x = (card.X + 16) * scale;
            ShellText.DrawText(pixels, width, height, stride, ShellText.Fit(toast.App, 12, textWidth), x,
                (card.Y + 11) * scale, 0xFFB8B8BF, 12, scale);
            ShellText.DrawText(pixels, width, height, stride, "×", (card.X + card.W - 26) * scale,
                (card.Y + 9) * scale, 0xFFB8B8BF, 17, scale);
            ShellText.DrawText(pixels, width, height, stride, ShellText.Fit(toast.Title, 16, textWidth), x,
                (card.Y + 31) * scale, 0xFFF4F4F5, 16, scale);
            ShellText.DrawText(pixels, width, height, stride, ShellText.Fit(toast.Body, 13, textWidth), x,
                (card.Y + 57) * scale, 0xFFD9D9DF, 13, scale);
        }
    }

    private static Rect Card(int width, int index)
    {
        var cardWidth = Math.Clamp(width - 32, 0, 440);
        return new Rect((width - cardWidth) / 2, 16 + index * (CardHeight + CardGap), cardWidth, CardHeight);
    }

    private void NotifyClosed(Toast toast, NotificationCloseReason reason)
    {
        if (toast.Key.AppId is null)
        {
            Closed?.Invoke(toast.Key.Number, reason);
        }
    }

    private static string Clean(string text, int maxLength) =>
        new string(text.Take(maxLength).Select(character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();

    private sealed record Toast(NotificationKey Key, string App, string Title, string Body, long Deadline,
        bool ShowInDashboard, NotificationSource? Source, Action<uint>? DefaultAction);
}
