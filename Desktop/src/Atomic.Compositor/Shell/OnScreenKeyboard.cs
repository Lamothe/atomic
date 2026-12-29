using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>Modifier bits in the seat's US XKB keymap.</summary>
[Flags]
internal enum OnScreenModifiers
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 2,
    Alt = 1 << 3,
}

internal sealed class OnScreenKeyboard
{
    internal const string DesktopId = "org.atomic.Keyboard.desktop";
    internal const string Name = "Keyboard";
    internal volatile bool IsOpen;
    internal volatile OnScreenModifiers Latched;
    internal volatile OnScreenModifiers Physical;
    internal FrostedGlass Glass { get; } = new();
    private volatile KeyboardLayout? _layout;

    internal KeyboardLayout Layout(int width, int height)
    {
        if (_layout is { } layout && layout.OutputSize == (width, height))
        {
            return layout;
        }
        return _layout = KeyboardLayout.Create(width, height);
    }

    internal void Draw(Span<byte> pixels, int stride, int scale, KeyboardLayout layout,
        in DamageRect damage, (int X, int Y)? pointer)
    {
        Glass.Draw(pixels, stride, layout.Bounds, Chrome.PanelRadius, scale, damage);
        var modifiers = Latched | Physical;
        DrawLabel(pixels, stride, scale, layout.Title, damage, Name, 14, Chrome.PanelSecondaryText, centred: false);
        DrawKey(layout.Dismiss, "×", active: false, em: 20, pixels, stride, scale, damage, pointer);
        foreach (var (bounds, key) in layout.Keys)
        {
            if (damage.Intersects(bounds.ToDamage(scale)))
            {
                DrawKey(bounds, key.Label(modifiers), (modifiers & key.Modifier) != 0, key.Caption is null ? 20 : 15,
                    pixels, stride, scale, damage, pointer);
            }
        }
    }

    private static void DrawKey(Rect bounds, string label, bool active, int em, Span<byte> pixels, int stride,
        int scale, in DamageRect damage, (int X, int Y)? pointer)
    {
        var hovered = pointer is { } point && bounds.Contains(point.X, point.Y);
        var colour = active ? 0xD13584E4u : hovered ? 0x44FFFFFFu : 0x1FFFFFFFu;
        Chrome.BlendRoundedRect(pixels, stride, bounds, 8, colour, scale, damage);
        DrawLabel(pixels, stride, scale, bounds, damage, label, em, Chrome.PanelText, centred: true);
    }

    private static void DrawLabel(Span<byte> pixels, int stride, int scale, Rect bounds, in DamageRect damage,
        string label, int em, uint colour, bool centred)
    {
        var clip = bounds.ToDamage(scale).Intersect(damage);
        if (clip.IsEmpty)
        {
            return;
        }
        em = Math.Min(em, bounds.H - 2);
        if (em < 8)
        {
            return;
        }
        var textWidth = ShellText.Measure(label, em * scale).Width;
        while (em > 8 && textWidth > (bounds.W - 4) * scale)
        {
            textWidth = ShellText.Measure(label, --em * scale).Width;
        }
        if (textWidth > bounds.W * scale)
        {
            return;
        }
        var x = bounds.X * scale + (centred ? (bounds.W * scale - textWidth) / 2 : 0);
        var y = ShellText.InkCenteredY(label, em, bounds, scale);
        // Text blends into the glass, so it must not touch undamaged pixels
        // (which may already contain the same glyph from an earlier frame).
        ShellText.DrawText(pixels[((clip.Y * stride) + (clip.X * 4))..], clip.W, clip.H, stride, label,
            x - clip.X, y - clip.Y, colour, em, scale);
    }
}

internal readonly record struct OnScreenKey(ushort Code, string? Caption = null, int Units = 2,
    OnScreenModifiers Modifier = OnScreenModifiers.None)
{
    internal string Label(OnScreenModifiers modifiers) => Caption ??
        UsKeyText.Map(Code, (modifiers & OnScreenModifiers.Shift) != 0)?.ToString() ?? "";
}

internal sealed class KeyboardLayout
{
    internal static readonly OnScreenKey HideKey = new(0, "×");

    private static readonly OnScreenKey[][] Rows =
    [
        [new(InputConstants.KeyEsc, "Esc"), new(41), .. Range(2, 12), new(InputConstants.KeyBackspace, "Backspace", 4)],
        [new(InputConstants.KeyTab, "Tab", 3), .. Range(16, 12), new(43, Units: 3)],
        [.. Range(30, 11), new(InputConstants.KeyEnter, "Enter", 5)],
        [new(InputConstants.KeyLeftShift, "Shift", 4, OnScreenModifiers.Shift), .. Range(44, 10), new(InputConstants.KeyDelete, "Del", 3)],
        [new(InputConstants.KeyLeftCtrl, "Ctrl", 3, OnScreenModifiers.Control), new(InputConstants.KeyLeftAlt, "Alt", 3, OnScreenModifiers.Alt),
            new(InputConstants.KeySpace, "Space", 13), new(InputConstants.KeyLeft, "←"), new(InputConstants.KeyUp, "↑"),
            new(InputConstants.KeyDown, "↓"), new(InputConstants.KeyRight, "→")],
    ];

    private KeyboardLayout((int Width, int Height) outputSize) => OutputSize = outputSize;
    internal (int Width, int Height) OutputSize { get; }
    internal Rect Bounds { get; private init; }
    internal Rect Title { get; private init; }
    internal Rect Dismiss { get; private init; }
    internal IReadOnlyList<(Rect Bounds, OnScreenKey Key)> Keys { get; private init; } = [];

    internal (Rect Bounds, OnScreenKey Key)? Hit((int X, int Y) point)
    {
        if (Dismiss.Contains(point.X, point.Y))
        {
            return (Dismiss, HideKey);
        }
        foreach (var cell in Keys)
        {
            if (cell.Bounds.Contains(point.X, point.Y))
            {
                return cell;
            }
        }
        return null;
    }

    internal static KeyboardLayout Create(int width, int height)
    {
        const int margin = 8;
        const int pad = 12;
        const int headerHeight = 32;
        const int gap = 4;
        var size = (width, height);
        var panelWidth = Math.Min(968, width - 2 * margin);
        var bottom = height - Shell.BarHeight - margin;
        var keyHeight = Math.Min(50, (bottom - margin - 2 * pad - headerHeight - gap * Rows.Length) / Rows.Length);
        if (panelWidth < 240 || keyHeight < 14)
        {
            return new(size);
        }
        var panelHeight = 2 * pad + headerHeight + (keyHeight + gap) * Rows.Length;
        var bounds = new Rect((width - panelWidth) / 2, bottom - panelHeight, panelWidth, panelHeight);
        var dismiss = new Rect(bounds.X + bounds.W - pad - 40, bounds.Y + pad, 40, headerHeight);
        var keys = new List<(Rect, OnScreenKey)>();
        var y = bounds.Y + pad + headerHeight + gap;
        foreach (var row in Rows)
        {
            var units = row.Sum(key => key.Units);
            var available = panelWidth - 2 * pad - gap * (row.Length - 1);
            var usedUnits = 0;
            var x = bounds.X + pad;
            foreach (var key in row)
            {
                var keyWidth = available * (usedUnits + key.Units) / units - available * usedUnits / units;
                keys.Add((new Rect(x, y, keyWidth, keyHeight), key));
                usedUnits += key.Units;
                x += keyWidth + gap;
            }
            y += keyHeight + gap;
        }
        return new(size)
        {
            Bounds = bounds,
            Title = new(bounds.X + pad + 2, dismiss.Y, dismiss.X - bounds.X - pad - 6, dismiss.H),
            Dismiss = dismiss,
            Keys = keys,
        };
    }

    private static IEnumerable<OnScreenKey> Range(int start, int count) =>
        Enumerable.Range(start, count).Select(code => new OnScreenKey((ushort)code));
}
