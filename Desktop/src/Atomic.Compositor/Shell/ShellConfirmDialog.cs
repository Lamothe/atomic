using System.Runtime.InteropServices;
using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// The shell's own confirmation dialog: a centred, modal panel drawn and
/// hit-tested by the compositor itself. It replaces the separate GTK helper
/// process the power actions used to spawn — that process cost a second or
/// two of startup on every click, and could not start at all from a session
/// whose install directory an RPM update had removed, which silently ate
/// Log Out / Restart / Shut Down clicks. Drawing it here makes it appear on
/// the next frame and removes the external dependency entirely.
///
/// Esc (and clicking Cancel) declines; clicking the destructive button, or
/// pressing its mnemonic with Alt held, confirms. Clicks elsewhere are
/// consumed without dismissing, matching the old modal GTK dialog.
/// </summary>
internal sealed class ShellConfirmDialog
{
    private const int PanelWidth = 420;
    private const int Pad = 24;
    private const int Gap = 8;
    private const int ButtonHeight = 36;
    private const int ButtonGap = 12;
    private const int ButtonTopGap = 20;
    private const int HeadingEm = 20;
    private const int BodyEm = 13;
    private const int ButtonEm = 13;

    private const uint ConfirmBackground = 0xFFB3261E;
    private const uint ConfirmHoverBackground = 0xFFC33B34;
    private const uint ConfirmText = 0xFFFFFFFF;
    private const uint CancelBackground = Chrome.PanelControlBackground;
    private const uint CancelText = Chrome.PanelText;

    private TaskCompletionSource<bool>? _pending;
    private string _heading = "";
    private string _body = "";
    private string _confirmLabel = "";
    private (int X, int Y)? _pointer;

    internal bool IsOpen => _pending is not null;
    internal string Heading => _heading;
    internal string Body => _body;

    /// <summary>The confirm button's label, without the GTK mnemonic underscore.</summary>
    internal string ConfirmLabel => _confirmLabel;

    /// <summary>Called whenever the open dialog needs a repaint.</summary>
    internal Action? Dirty { get; set; }

    /// <summary>
    /// Opens the dialog and completes with true only if it is confirmed.
    /// A second ask while one is open declines immediately; the caller
    /// (SystemActions) already serialises asks, so this is just a guard.
    /// </summary>
    internal Task<bool> Ask(string heading, string body, string label)
    {
        if (_pending is not null)
        {
            return Task.FromResult(false);
        }

        _heading = heading;
        _body = body;
        _confirmLabel = label.TrimStart('_');
        _pointer = null;
        _pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dirty?.Invoke();
        return _pending.Task;
    }

    internal void Cancel() => Complete(false);

    private void Complete(bool confirmed)
    {
        if (_pending is not { } pending)
        {
            return;
        }

        _pending = null;
        _pointer = null;
        Dirty?.Invoke();
        pending.TrySetResult(confirmed);
    }

    /// <summary>
    /// A key press while the dialog is open. True = consumed. Esc declines;
    /// Alt plus the confirm label's first letter confirms (the mnemonic the
    /// old GTK dialog honoured), as does Alt+C for Cancel.
    /// </summary>
    internal bool HandleKey(ushort code, bool altDown)
    {
        if (!IsOpen)
        {
            return false;
        }

        if (code == InputConstants.KeyEsc)
        {
            Cancel();
            return true;
        }

        if (altDown && _confirmLabel.Length > 0 && code == KeyFor(_confirmLabel[0]))
        {
            Complete(true);
            return true;
        }

        if (altDown && code == InputConstants.KeyC)
        {
            Cancel();
            return true;
        }

        return false;
    }

    private static ushort KeyFor(char letter) => char.ToUpperInvariant(letter) switch
    {
        'L' => InputConstants.KeyL,
        'R' => InputConstants.KeyR,
        'S' => InputConstants.KeyS,
        'C' => InputConstants.KeyC,
        _ => 0,
    };

    /// <summary>Moves the hover pointer; true when a button's hover state changed.</summary>
    internal bool PointerMoved(int outputWidth, int outputHeight, (int X, int Y) point)
    {
        if (!IsOpen || _pointer == point)
        {
            return false;
        }

        var panel = PanelRect(outputWidth, outputHeight);
        var before = HoveredButton(panel, _pointer);
        _pointer = point;
        return HoveredButton(panel, point) != before;
    }

    private static int HoveredButton(Rect panel, (int X, int Y)? point) =>
        point is not { } p ? -1 :
        ConfirmButton(panel).Contains(p.X, p.Y) ? 1 :
        CancelButton(panel).Contains(p.X, p.Y) ? 0 : -1;

    /// <summary>
    /// A press at the point. True when the press landed on the dialog (and
    /// was therefore consumed), whether or not it answered it.
    /// </summary>
    internal bool Press(int outputWidth, int outputHeight, int x, int y)
    {
        if (!IsOpen)
        {
            return false;
        }

        var panel = PanelRect(outputWidth, outputHeight);
        if (ConfirmButton(panel).Contains(x, y))
        {
            Complete(true);
        }
        else if (CancelButton(panel).Contains(x, y))
        {
            Complete(false);
        }

        return true;
    }

    internal Rect PanelRect(int outputWidth, int outputHeight)
    {
        var width = Math.Min(PanelWidth, Math.Max(0, outputWidth - 32));
        var height = PanelHeight(width);
        return new Rect(
            Math.Clamp((outputWidth - width) / 2, 0, Math.Max(0, outputWidth - width)),
            Math.Clamp((outputHeight - height) / 2, 0, Math.Max(0, outputHeight - height)),
            width, height);
    }

    private int PanelHeight(int width) =>
        Pad + ShellText.LineHeight(HeadingEm) + Gap + ShellText.LineHeight(BodyEm) +
        ButtonTopGap + ButtonHeight + Pad;

    internal static Rect CancelButton(Rect panel) => ButtonRow(panel, cancel: true);

    internal static Rect ConfirmButton(Rect panel) => ButtonRow(panel, cancel: false);

    private static Rect ButtonRow(Rect panel, bool cancel)
    {
        var inner = panel.W - (2 * Pad) - ButtonGap;
        var buttonWidth = Math.Max(0, inner / 2);
        var x = cancel ? panel.X + Pad : panel.X + Pad + buttonWidth + ButtonGap;
        return new Rect(x, panel.Y + panel.H - Pad - ButtonHeight, buttonWidth, ButtonHeight);
    }

    internal void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage)
    {
        if (!IsOpen)
        {
            return;
        }

        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        var logicalWidth = width / scale;
        var logicalHeight = height / scale;
        var panel = PanelRect(logicalWidth, logicalHeight);

        // Dim everything behind the dialog inside the damaged region. The
        // damage is the full frame when the dialog opens or closes, and
        // just the panel for hover moves, where outside pixels are already
        // dimmed from the opening frame.
        var region = damage.Intersect(DamageRect.For(width, height));
        if (!region.IsEmpty)
        {
            var words = MemoryMarshal.Cast<byte, uint>(pixels);
            var pitch = stride / 4;
            for (var y = region.Y; y < region.Y + region.H; y++)
            {
                var row = y * pitch;
                for (var x = region.X; x < region.X + region.W; x++)
                {
                    // Never inside the panel's bounds: a hover repaint damages
                    // exactly there, and re-blending would double-dim the
                    // corners outside the panel's rounded shape.
                    if (x >= panel.X * scale && x < (panel.X + panel.W) * scale &&
                        y >= panel.Y * scale && y < (panel.Y + panel.H) * scale)
                    {
                        continue;
                    }
                    Blitter.Blend(ref words[row + x], 0x80000000);
                }
            }
        }

        Chrome.DrawPanel(pixels, clipW, clipH, stride, panel, scale);

        var textWidth = panel.W - (2 * Pad);
        var heading = ShellText.Fit(_heading, HeadingEm, textWidth);
        var body = ShellText.Fit(_body, BodyEm, textWidth);
        var headingY = panel.Y + Pad;
        DrawCentred(pixels, clipW, clipH, stride, scale, heading, HeadingEm, panel, headingY, Chrome.PanelText);
        DrawCentred(pixels, clipW, clipH, stride, scale, body, BodyEm, panel,
            headingY + ShellText.LineHeight(HeadingEm) + Gap, Chrome.PanelSecondaryText);

        DrawButton(pixels, clipW, clipH, stride, scale, CancelButton(panel), "Cancel",
            CancelBackground, CancelText, hovered: _pointer is { } p && CancelButton(panel).Contains(p.X, p.Y));
        DrawButton(pixels, clipW, clipH, stride, scale, ConfirmButton(panel), _confirmLabel,
            ConfirmBackground, ConfirmText, hovered: _pointer is { } q && ConfirmButton(panel).Contains(q.X, q.Y),
            hoverBackground: ConfirmHoverBackground);
    }

    private static void DrawCentred(Span<byte> pixels, int clipW, int clipH, int stride, int scale,
        string text, int em, Rect panel, int top, uint colour)
    {
        var width = ShellText.Measure(text, em).Width;
        var x = panel.X + Math.Max(0, (panel.W - width) / 2);
        ShellText.DrawText(pixels, clipW, clipH, stride, text, x * scale, top * scale, colour, em, scale);
    }

    private static void DrawButton(Span<byte> pixels, int clipW, int clipH, int stride, int scale,
        Rect button, string label, uint background, uint textColour, bool hovered, uint? hoverBackground = null)
    {
        Chrome.FillRoundedRect(pixels, clipW, clipH, stride, button, 10,
            hovered ? hoverBackground ?? background : background, scale);
        if (hovered && hoverBackground is null)
        {
            Chrome.BlendRoundedRect(pixels, stride, button, 10, 0x20FFFFFF, scale,
                DamageRect.For(clipW, clipH));
        }

        var textWidth = ShellText.Measure(label, ButtonEm).Width;
        var x = button.X + Math.Max(0, (button.W - textWidth) / 2);
        var y = ShellText.InkCenteredY(label, ButtonEm, button, scale);
        ShellText.DrawText(pixels, clipW, clipH, stride, ShellText.Fit(label, ButtonEm, Math.Max(0, button.W - 16)),
            x * scale, y, textColour, ButtonEm, scale);
    }
}
