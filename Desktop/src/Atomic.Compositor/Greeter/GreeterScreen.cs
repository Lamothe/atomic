using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>
/// Draws the login form over the wallpaper with the shell's own drawing
/// primitives and output scale.
/// </summary>
internal sealed class GreeterScreen : ISceneOverlay
{
    internal const int CaretBlinkMilliseconds = 530;

    private const int FieldOpacity = 56;
    private const int FocusedFieldOpacity = 64;
    private const int FieldHighlight = 15;
    private const uint TitleColour = 0xFFFFFFFF;
    private const uint TextColour = 0xFFE9ECF1;
    private const uint MutedColour = 0xFFD9E1EB;
    private const uint PlaceholderColour = 0xFFC6CED7;
    private const uint ErrorColour = 0xFFFFB4B4;

    private const int TitleEm = 38;
    private const int LabelEm = 14;
    private const int ValueEm = 20;
    private const int StatusEm = 15;
    private const int KeyEm = 26;
    private const int ActionEm = 16;

    /// <summary>Longest masked run drawn; a pasted 128-character secret must not escape the field.</summary>
    private const int MaxMask = 32;

    private const int FieldInset = 18;

    private readonly GreeterState _state;
    private readonly IconImage? _wallpaper;
    private readonly Func<long> _milliseconds;
    private readonly Func<(int X, int Y)>? _pointer;
    private readonly Func<bool>? _cursorVisible;
    private readonly bool _unlock;
    private long _caretEpoch;
    private (int Width, int Height, int Scale) _backdropSize;
    private uint[]? _backdrop;

    internal GreeterScreen(GreeterState state, IconImage? wallpaper = null, Func<long>? milliseconds = null,
        Func<(int X, int Y)>? pointer = null, Func<bool>? cursorVisible = null, bool unlock = false)
    {
        _state = state;
        _unlock = unlock;
        _wallpaper = wallpaper;
        _pointer = pointer;
        _cursorVisible = cursorVisible;
        _milliseconds = milliseconds ?? (() => Environment.TickCount64);
        RestartCaretBlink();
    }

    internal void RestartCaretBlink() => Interlocked.Exchange(ref _caretEpoch, _milliseconds());

    private bool CaretVisible =>
        Math.Max(0, _milliseconds() - Interlocked.Read(ref _caretEpoch)) / CaretBlinkMilliseconds % 2 == 0;

    /// <summary>The echo-off rendering of a secret: one bullet per character, capped.</summary>
    internal static string Mask(string secret) =>
        new string('•', Math.Min(secret.Length, MaxMask));

    /// <summary>
    /// The secret field's text. A secret prompt is masked; a visible prompt
    /// (an OTP, a printed code) is echoed, because greetd said so.
    /// </summary>
    internal static string SecretText(GreeterSnapshot snapshot)
    {
        if (snapshot.Secret.Length > 0)
        {
            return snapshot.SecretPrompt ? Mask(snapshot.Secret) : snapshot.Secret;
        }

        return snapshot.AwaitingInput
            ? (snapshot.SecretPrompt ? "Response (hidden)" : "Response")
            : snapshot.Mode == GreeterMode.Pin ? "PIN" : "Password";
    }

    public void Draw(Span<byte> pixels, int width, int height, int stride, int scale)
    {
        DrawBackdrop(pixels, width, height, stride, scale);

        var snapshot = _state.Snapshot();
        var layout = GreeterLayout.Compute(width, height, scale, snapshot.HasKeypad);
        var pointer = _pointer?.Invoke();
        var damage = DamageRect.For(width, height);

        DrawText(pixels, width, height, stride, layout.Title, "ATOMIC", TitleColour, TitleEm, scale, centred: true);

        var showCaret = (!snapshot.Busy || snapshot.AwaitingInput) && CaretVisible;
        var usernameFocused = snapshot.Focus == GreeterField.Username;
        var secretFocused = snapshot.Focus == GreeterField.Secret;

        if (snapshot.Username.Length > 0 && !usernameFocused)
        {
            DrawText(pixels, width, height, stride, layout.UsernameField,
                Fit(snapshot.Username, ValueEm, layout.UsernameField.W), TextColour, ValueEm, scale, centred: true);
        }
        else
        {
            DrawText(pixels, width, height, stride, layout.UsernameLabel, "Username", MutedColour, LabelEm, scale);
            DrawField(
                pixels, width, height, stride, layout.UsernameField, usernameFocused,
                snapshot.Username.Length > 0 ? snapshot.Username : "Your username",
                snapshot.Username.Length > 0 ? TextColour : PlaceholderColour,
                showCaret && usernameFocused,
                snapshot.Username.Length == 0,
                scale);
        }

        var credentialText = SecretText(snapshot);
        var hasCredential = snapshot.Secret.Length > 0;
        var credentialColour = hasCredential ? TextColour : PlaceholderColour;
        DrawField(
            pixels, width, height, stride, layout.SecretField, secretFocused,
            credentialText, credentialColour,
            showCaret && secretFocused && !snapshot.HasKeypad,
            !hasCredential, scale, centred: snapshot.HasKeypad);

        var (status, statusColour) = StatusFor(snapshot);
        if (status.Length > 0)
        {
            DrawText(
                pixels, width, height, stride, layout.StatusLine,
                Fit(status, StatusEm, layout.StatusLine.W),
                statusColour, StatusEm, scale, centred: true);
        }

        void Button(Span<byte> frame, Rect bounds, string label, uint fill, uint hoverFill, int em = ActionEm)
        {
            var enabled = !snapshot.Busy || snapshot.AwaitingInput;
            var hovered = enabled && pointer is { } point && bounds.Contains(point.X, point.Y);
            var tint = hovered ? hoverFill : fill;
            Chrome.BlendRoundedRect(frame, stride, bounds, Math.Min(14, bounds.H / 2),
                enabled ? tint : 0x1AFFFFFF, scale, damage);
            em = Math.Min(em, Math.Max(1, bounds.H - 4));
            DrawText(frame, width, height, stride, bounds, Fit(label, em, bounds.W),
                enabled ? TextColour : PlaceholderColour, em, scale, centred: true);
        }

        const uint keyFill = 0x36F5F7FF;
        const uint keyHover = 0x60F5F7FF;
        const uint submitFill = 0xF0265493;
        const uint submitHover = 0xF03067AC;

        var submit = snapshot.AwaitingInput ? "Continue" : _unlock ? "Unlock" : "Sign in";
        if (snapshot.HasKeypad)
        {
            for (var index = 0; index < GreeterLayout.Keypad.Length; index++)
            {
                var key = GreeterLayout.Keypad[index];
                var label = key switch
                {
                    '<' => "Delete",
                    '>' => submit,
                    _ => key.ToString(),
                };

                var isSubmit = key == '>';
                Button(pixels, layout.KeyBounds(index), label, isSubmit ? submitFill : keyFill,
                    isSubmit ? submitHover : keyHover, char.IsAsciiDigit(key) ? KeyEm : ActionEm);
            }
        }
        else
        {
            Button(pixels, layout.Actions, submit, submitFill, submitHover);
        }

        var modeLabel = snapshot.AwaitingInput ? "Cancel"
            : snapshot.Mode == GreeterMode.Pin ? "Use password (F2)" : "Use PIN (F2)";
        Button(pixels, layout.ModeSwitch, modeLabel, 0x1EFFFFFF, 0x40FFFFFF);

        if (pointer is { } cursor && _cursorVisible?.Invoke() != false)
        {
            CursorSprite.Draw(pixels, width, height, stride, cursor.X * scale, cursor.Y * scale, scale);
        }
    }

    private void DrawBackdrop(Span<byte> pixels, int width, int height, int stride, int scale)
    {
        if (_wallpaper is null)
        {
            Background.Render(pixels, width, height, stride);
            return;
        }

        if (_backdrop is null || _backdropSize != (width, height, scale))
        {
            // Blur at a quarter of logical resolution, then cache the full frame.
            // Typing repaints the form without resizing or blurring the image again.
            var smallWidth = Math.Max(1, width / (4 * scale));
            var smallHeight = Math.Max(1, height / (4 * scale));
            var small = WallpaperFit.Scale(_wallpaper.Pixels, _wallpaper.Width, _wallpaper.Height, smallWidth, smallHeight);
            new FrostedGlass(tinted: false).BlurBackdrop(MemoryMarshal.AsBytes(small.AsSpan()), smallWidth, smallHeight, 9, 155);
            _backdrop = WallpaperFit.Scale(small, smallWidth, smallHeight, width, height);
            _backdropSize = (width, height, scale);
        }

        var rows = MemoryMarshal.Cast<byte, uint>(pixels);
        for (var y = 0; y < height; y++)
        {
            _backdrop.AsSpan(y * width, width).CopyTo(rows.Slice(y * (stride / 4), width));
        }
    }

    private static (string Text, uint Colour) StatusFor(GreeterSnapshot snapshot)
    {
        if (snapshot.MessageIsError)
        {
            return (snapshot.Message, ErrorColour);
        }

        if (snapshot.Prompt.Length > 0)
        {
            return (snapshot.Prompt, TextColour);
        }

        if (snapshot.Message.Length > 0)
        {
            return (snapshot.Message, MutedColour);
        }

        return (snapshot.Busy && !snapshot.AwaitingInput ? "Signing in…" : string.Empty, MutedColour);
    }

    private static void DrawField(
        Span<byte> pixels,
        int width,
        int height,
        int stride,
        Rect field,
        bool focused,
        string text,
        uint textColour,
        bool caret,
        bool placeholder,
        int scale,
        bool centred = false)
    {
        var damage = DamageRect.For(width, height);
        var radius = Math.Min(16, Math.Min(field.H, field.W) / 2);
        var bounds = field.ToDamage(scale);
        var visible = bounds.Intersect(damage);
        var fadeHeight = Math.Max(1, bounds.H - 1);
        var baseOpacity = focused ? FocusedFieldOpacity : FieldOpacity;
        for (var y = visible.Y; y < visible.Y + visible.H; y++)
        {
            var opacity = baseOpacity + (FieldHighlight * (bounds.Y + fadeHeight - y) / fadeHeight);
            var tint = ((uint)opacity << 24) | 0x00FFFFFF;
            Chrome.BlendRoundedRect(pixels, stride, field, radius, tint, scale, new DamageRect(visible.X, y, visible.W, 1));
        }

        var inset = new Rect(field.X + FieldInset, field.Y, Math.Max(0, field.W - (2 * FieldInset)), field.H);
        var visibleText = Fit(text, ValueEm, inset.W);
        DrawText(pixels, width, height, stride, inset, visibleText, textColour, ValueEm, scale, centred);

        if (!caret)
        {
            return;
        }

        // The caret sits after real text; a placeholder is not text, so the
        // caret goes to the start of the field.
        var (textWidth, lineHeight) = ShellText.Measure(visibleText, ValueEm);
        var caretX = inset.X + (placeholder ? -4 : textWidth + 2);
        if (caretX + 2 >= field.X + field.W)
        {
            return;
        }

        var top = field.Y + ((field.H - lineHeight) / 2) + 2;
        Chrome.FillRect(pixels, width, height, stride, new Rect(caretX, top, 2, Math.Max(2, lineHeight - 4)), TextColour, scale);
    }

    /// <summary>
    /// Draws one line vertically centred in a logical box. ShellText takes
    /// physical pixels and a logical em, so the box's origin is scaled here
    /// and nowhere else.
    /// </summary>
    private static void DrawText(
        Span<byte> pixels,
        int width,
        int height,
        int stride,
        Rect box,
        string text,
        uint colour,
        int em,
        int scale,
        bool centred = false)
    {
        if (text.Length == 0 || box.W <= 0 || box.H <= 0)
        {
            return;
        }

        var (textWidth, lineHeight) = ShellText.Measure(text, em);
        var x = centred ? box.X + Math.Max(0, (box.W - textWidth) / 2) : box.X;
        var y = box.Y + Math.Max(0, (box.H - lineHeight) / 2);
        ShellText.DrawText(pixels, width, height, stride, text, x * scale, y * scale, colour, em, scale);
    }

    /// <summary>Trims text with an ellipsis until it fits the given logical width.</summary>
    private static string Fit(string text, int em, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return string.Empty;
        }

        if (ShellText.Measure(text, em).Width <= maxWidth)
        {
            return text;
        }

        var trimmed = text;
        while (trimmed.Length > 0 && ShellText.Measure(trimmed + "…", em).Width > maxWidth)
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.Length == 0 ? "…" : trimmed + "…";
    }
}
