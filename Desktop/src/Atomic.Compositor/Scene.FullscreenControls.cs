namespace Atomic.Desktop.Compositor;

internal readonly record struct FullscreenPress(XdgToplevelHandler Window, FullscreenAction Action);

public sealed partial class Scene
{
    // Request and paint state live under the scene gate. Hit-testing uses the
    // last sampled position, not the destination of the slide.
    private XdgToplevelHandler? _fullscreenWindow;
    private bool _fullscreenControlsRevealed;
    private ShellTransition _fullscreenControlsSlide;
    private FullscreenPaint _fullscreenPainted;

    private readonly record struct FullscreenPaint(XdgToplevelHandler? Window, FullscreenControls Controls,
        FullscreenAction? Hovered, DockLabel? Label)
    {
        internal DamageRect ToDamage(int scale) => Controls.ToDamage(scale).Union(Label?.Bounds.ToDamage(scale) ?? default);
    }

    internal void UpdateFullscreenControlsReveal(bool canReveal)
    {
        lock (_gate)
        {
            if (!canReveal)
            {
                CancelFullscreenControlsReveal();
                return;
            }

            var reveal = _cursor.Y < (_fullscreenControlsRevealed
                ? FullscreenControls.KeepOpenHeight : FullscreenControls.RevealEdge);
            if (reveal && !_fullscreenControlsRevealed)
            {
                var window = FullscreenControlsCandidate();
                if (window != _fullscreenWindow)
                    _fullscreenControlsSlide = default;
                _fullscreenWindow = window;
                reveal = window is not null;
            }
            if (reveal != _fullscreenControlsRevealed)
            {
                _fullscreenControlsRevealed = reveal;
                MarkDirty(FullscreenControls.Layout(OutputSize.Width, FullscreenControls.Margin).ToDamage(Scale));
            }
        }
    }

    internal void CancelFullscreenControlsReveal()
    {
        lock (_gate)
        {
            if (_fullscreenWindow is null)
                return;

            _fullscreenWindow = null;
            _fullscreenControlsRevealed = false;
            _fullscreenControlsSlide = default;
            MarkDirty(_fullscreenPainted.ToDamage(Scale));
        }
    }

    // Call under the scene gate. A covered, minimised or moved window must
    // never be acted on by controls left behind on this output.
    private XdgToplevelHandler? FullscreenControlsCandidate() =>
        !_desktopActive || TouchscreenCursorHidden || Overlay is not null || _popupGrabs.Count != 0 ||
        Shell is null or { Dashboard.IsOpen: true } or { Screenshot.IsSelecting: true } or
            { ConfirmDialog.IsOpen: true } or { Switcher.IsOpen: true } or { Settings.IsOpen: true } or
            { DockMenu: not null } or { TaskbarPress: not null }
        ? null : TopmostVisible()?.XdgRole?.Toplevel is { IsFullscreen: true } top ? top : null;

    internal FullscreenPress? FullscreenControlAt(int x, int y)
    {
        lock (_gate)
        {
            return _fullscreenWindow is { } window && window == _fullscreenPainted.Window &&
                _fullscreenPainted.Controls.Hit(x, y) is { } action && window == FullscreenControlsCandidate()
                ? new FullscreenPress(window, action) : null;
        }
    }

    internal bool CompleteFullscreenPress(FullscreenPress press, int x, int y)
    {
        lock (_gate)
        {
            if (FullscreenControlAt(x, y) != press)
                return false;

            CancelFullscreenControlsReveal();
            if (press.Action == FullscreenAction.ExitFullscreen)
                press.Window.SetFullscreen(false);
            return true;
        }
    }

    private void AdvanceFullscreenControls(long now)
    {
        if (_fullscreenWindow is { } window && window != FullscreenControlsCandidate())
            CancelFullscreenControlsReveal();

        var paint = default(FullscreenPaint);
        if (_fullscreenWindow is not null)
        {
            var progress = AnimateShell
                ? _fullscreenControlsSlide.Advance(now, _fullscreenControlsRevealed, FullscreenControls.SlideMilliseconds)
                : _fullscreenControlsRevealed ? 1 : 0;
            const int travel = FullscreenControls.Diameter + FullscreenControls.Margin;
            var y = (int)Math.Round(progress * travel) - FullscreenControls.Diameter;
            if (y > -FullscreenControls.Diameter)
            {
                var width = OutputSize.Width;
                var controls = FullscreenControls.Layout(width, y);
                var hovered = controls.Hit(_cursor.X, _cursor.Y);
                paint = new FullscreenPaint(_fullscreenWindow, controls, hovered, controls.HoverLabel(hovered, width));
            }
            else if (!_fullscreenControlsRevealed && !_fullscreenControlsSlide.InProgress)
            {
                _fullscreenWindow = null;
            }
        }
        if (paint != _fullscreenPainted)
        {
            _damage.Add(_fullscreenPainted.ToDamage(Scale));
            _damage.Add(paint.ToDamage(Scale));
            _fullscreenPainted = paint;
        }
    }

    private void DrawFullscreenControls(Span<byte> pixels, int stride, int scale, in DamageRect damage)
    {
        FullscreenPaint paint;
        lock (_gate)
        {
            paint = _fullscreenPainted;
        }
        paint.Controls.Draw(pixels, stride, scale, paint.Hovered, damage);
        paint.Label?.Draw(pixels, stride, scale, damage);
    }
}
