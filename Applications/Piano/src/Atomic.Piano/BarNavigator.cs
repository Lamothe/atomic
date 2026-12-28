namespace Atomic.Piano;

/// <summary>A touch-sized scrub track with a native, keyboard-accessible exact bar picker.</summary>
internal sealed class BarNavigator
{
    private const double TrackX = 17;
    private const double Inset = 15;
    private readonly Gtk.Box box = Gtk.Box.New(Gtk.Orientation.Vertical, 3);
    private readonly Gtk.DrawingArea track = Gtk.DrawingArea.New();
    private readonly Gtk.MenuButton jump = Gtk.MenuButton.New();
    private readonly Gtk.Label badge = Gtk.Label.New("");
    private readonly Gtk.SpinButton number = Gtk.SpinButton.NewWithRange(1, 1, 1);
    private readonly Gtk.Popover popover = Gtk.Popover.New();
    private MidiBarNavigation? bars;
    private long current = 1;
    private long? dragging;
    private double dragOrigin;

    public event Action? SeekStarted;
    public event Action<int>? SeekMoved;
    public event Action<int>? SeekFinished;
    public event Action? SeekCancelled;

    public BarNavigator()
    {
        box.Visible = false;
        box.AddCssClass("piano-bar-navigator");
        badge.AddCssClass("numeric");
        badge.SetEllipsize(Pango.EllipsizeMode.End);
        badge.MaxWidthChars = 9;
        jump.Child = badge;
        jump.AddCssClass("piano-bar-jump");
        jump.TooltipText = "Go to bar";
        popover.Position = Gtk.PositionType.Left;
        jump.Popover = popover;
        box.Append(jump);

        var picker = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        picker.WidthRequest = 144;
        picker.MarginTop = picker.MarginBottom = picker.MarginStart = picker.MarginEnd = 8;
        var label = Gtk.Label.NewWithMnemonic("Go to _bar");
        label.Xalign = 0;
        label.AddCssClass("heading");
        label.MnemonicWidget = number;
        number.Numeric = true;
        number.AddCssClass("piano-bar-number");
        var go = Gtk.Button.NewWithLabel("Go");
        go.AddCssClass("suggested-action");
        go.AddCssClass("piano-bar-go");
        go.OnClicked += (_, _) => Jump();
        var enter = Gtk.EventControllerKey.New();
        enter.PropagationPhase = Gtk.PropagationPhase.Capture;
        enter.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval is not (0xff0d or 0xff8d)) // Return or keypad Enter
                return false;
            Jump();
            return true;
        };
        number.AddController(enter);
        picker.Append(label);
        picker.Append(number);
        picker.Append(go);
        popover.Child = picker;
        popover.OnMap += (_, _) =>
        {
            number.Value = current;
            number.GrabFocus();
            number.SelectRegion(0, -1);
        };

        track.ContentWidth = 76;
        track.ContentHeight = 38;
        track.Vexpand = true;
        track.TooltipText = "Tap or drag to seek by bar";
        track.SetDrawFunc(Draw);
        box.Append(track);

        var drag = Gtk.GestureDrag.New();
        drag.Button = 1;
        drag.OnDragBegin += (_, args) =>
        {
            if (bars is null || dragging is not null)
                return;
            dragOrigin = args.StartY;
            dragging = BarAt(dragOrigin);
            SeekStarted?.Invoke();
            ShowDrag();
        };
        drag.OnDragUpdate += (_, args) => Move(dragOrigin + args.OffsetY);
        drag.OnDragEnd += (_, args) =>
        {
            if (dragging is null || bars is not { } map)
                return;
            Move(dragOrigin + args.OffsetY);
            var step = map.StepFor(dragging.Value);
            dragging = null;
            Refresh();
            SeekFinished?.Invoke(step);
        };
        drag.OnCancel += (_, _) => Cancel();
        box.OnUnmap += (_, _) => Cancel();
        track.AddController(drag);
    }

    public Gtk.Widget Widget => box;
    public int BottomMargin { set => box.MarginBottom = value; }

    public void SetSong(MidiBarNavigation? map)
    {
        Cancel();
        bars = map;
        box.Visible = map is not null;
        if (map is null)
            return;
        current = 1;
        number.SetRange(1, map.Count);
        Refresh();
    }

    public void ShowPosition(int step, double? seconds)
    {
        if (bars is not { } map || dragging is not null)
            return;
        var at = seconds is { } time ? map.AtSongSeconds(time) : map.AtStep(step);
        if (at == current)
            return;
        current = at;
        Refresh();
    }

    public void Cancel()
    {
        if (dragging is null)
            return;
        dragging = null;
        Refresh();
        SeekCancelled?.Invoke();
    }

    private void Jump()
    {
        if (bars is not { } map)
            return;
        number.Update();
        var step = map.StepFor((long)number.Value);
        popover.Popdown();
        SeekStarted?.Invoke();
        SeekFinished?.Invoke(step);
    }

    private void Move(double y)
    {
        if (dragging is null || BarAt(y) == dragging)
            return;
        dragging = BarAt(y);
        ShowDrag();
    }

    private void ShowDrag()
    {
        Refresh();
        if (bars is { } map && dragging is { } bar)
            SeekMoved?.Invoke(map.StepFor(bar));
    }

    private void Refresh()
    {
        var bar = dragging ?? current;
        badge.Label_ = $"Bar {bar}";
        jump.TooltipText = $"Go to bar · {bar} of {bars?.Count}";
        track.QueueDraw();
    }

    private long BarAt(double y) => BarRailLayout.BarAt(y, track.GetHeight(), Inset, bars?.Count ?? 1);

    private void Draw(Gtk.DrawingArea area, Cairo.Context cr, int width, int height)
    {
        using (cr)
        {
            if (bars is not { } map)
                return;
            var count = map.Count;
            double Y(long bar) => BarRailLayout.Position(bar, height, Inset, count);
            var here = Y(dragging ?? current);
            cr.LineCap = Cairo.LineCap.Round;
            cr.LineWidth = 4;
            cr.SetSourceRgb(0.26, 0.25, 0.35);
            cr.MoveTo(TrackX, Y(1));
            cr.LineTo(TrackX, Math.Min(Y(1) - 0.1, Inset));
            cr.Stroke();
            if (here < Y(1))
            {
                cr.SetSourceRgb(0.55, 0.43, 0.79);
                cr.MoveTo(TrackX, Y(1));
                cr.LineTo(TrackX, here);
                cr.Stroke();
            }
            cr.LineWidth = 1;
            if (count <= (height - 2 * Inset) / 4)
            {
                cr.SetSourceRgb(0.43, 0.41, 0.55);
                for (long i = 1; i <= count; i++)
                {
                    cr.MoveTo(TrackX + 4, Y(i));
                    cr.LineTo(TrackX + 8, Y(i));
                }
                cr.Stroke();
            }
            foreach (var bar in BarRailLayout.Labels(count, height - 2 * Inset))
            {
                var y = Y(bar);
                cr.SetSourceRgb(0.62, 0.59, 0.73);
                cr.MoveTo(TrackX + 4, y);
                cr.LineTo(TrackX + 12, y);
                cr.Stroke();
                using var text = area.CreatePangoLayout(BarRailLayout.Label(bar));
                text.GetPixelSize(out _, out var textHeight);
                cr.SetSourceRgb(0.82, 0.81, 0.89);
                cr.MoveTo(TrackX + 17, y - textHeight / 2.0);
                PangoCairo.Functions.ShowLayout(cr, text);
            }
            cr.SetSourceRgb(0.74, 0.62, 0.99);
            cr.Arc(TrackX, here, dragging is null ? 6 : 8, 0, 2 * Math.PI);
            cr.Fill();
        }
    }
}

internal static class BarRailLayout
{
    public static double Position(long bar, double height, double inset, long count) =>
        height - inset - Math.Max(1, height - 2 * inset) * (bar - 1) / Math.Max(1, count - 1);

    public static long BarAt(double y, double height, double inset, long count) =>
        1 + (long)Math.Round(Math.Clamp((height - inset - y) / Math.Max(1, height - 2 * inset), 0, 1) * (count - 1));

    public static IEnumerable<long> Labels(long count, double space)
    {
        const double gap = 24;
        yield return 1;
        if (count <= 1 || space < gap)
            yield break;
        var wanted = (count - 1) * gap / space;
        long scale = 1;
        while (scale * 10 < wanted)
            scale *= 10;
        var interval = wanted <= scale ? scale : wanted <= 2 * scale ? 2 * scale : wanted <= 5 * scale ? 5 * scale : 10 * scale;
        for (var i = interval == 1 ? 2 : interval; i < count; i += interval)
        {
            if ((i - 1) * space / (count - 1) >= gap && (count - i) * space / (count - 1) >= gap)
                yield return i;
        }
        yield return count;
    }

    public static string Label(long bar) => bar switch
    {
        < 100_000 => bar.ToString(),
        < 1_000_000 => $"{bar / 1000}k",
        < 1_000_000_000 => $"{bar / 1_000_000}M",
        < 1_000_000_000_000 => $"{bar / 1_000_000_000}B",
        _ => $"{bar / 1_000_000_000_000}T",
    };
}
