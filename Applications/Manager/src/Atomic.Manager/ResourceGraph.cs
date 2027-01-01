using Gtk;

namespace Atomic.Manager;

internal sealed class ResourceGraph
{
    private const int Capacity = 25;
    private readonly Queue<double?> history = new(Capacity);
    private readonly Label value = new() { Label_ = "—", Xalign = 0, Ellipsize = Pango.EllipsizeMode.End };
    private readonly DrawingArea plot = new() { ContentHeight = 43, Hexpand = true };
    private long? lastSampleAt;

    public ResourceGraph(string title, string colour)
    {
        Widget = Box.New(Orientation.Vertical, 4);
        Widget.AddCssClass("manager-graph");
        Widget.AddCssClass(colour);
        Widget.Append(FleetRow.SectionLabel(title));
        value.AddCssClass("title-3");
        value.AddCssClass("numeric");
        Widget.Append(value);
        Widget.Append(plot);
        plot.SetDrawFunc(Draw);
    }

    public Box Widget { get; }

    public void Clear()
    {
        history.Clear();
        lastSampleAt = null;
    }

    public void Show(double? fraction, string tooltip, string? label = null, bool warn = false, bool append = true)
    {
        value.Label_ = label ?? (fraction is { } used ? $"{used * 100:0}%" : "—");
        Widget.TooltipText = tooltip;
        if (warn && fraction >= 0.9) Widget.AddCssClass("warning");
        else Widget.RemoveCssClass("warning");
        if (append)
        {
            var now = Environment.TickCount64;
            if (lastSampleAt is long previous)
            {
                // Do not join measurements across a missed polling interval.
                var missed = Math.Clamp((now - previous + 2500) / 5000 - 1, 0, Capacity - 1);
                for (var i = 0; i < missed; i++) Push(null);
            }
            Push(fraction);
            lastSampleAt = now;
        }
        plot.QueueDraw();
    }

    private void Push(double? sample)
    {
        if (history.Count == Capacity) history.Dequeue();
        history.Enqueue(sample);
    }

    private void Draw(DrawingArea area, Cairo.Context cr, int width, int height)
    {
        using (cr)
        {
            area.GetColor(out var colour);
            void Ink(double opacity) => cr.SetSourceRgba(colour.Red, colour.Green, colour.Blue, opacity);
            var bottom = height - 3d;
            var top = 3d;
            cr.LineWidth = 1;
            Ink(0.18);
            for (var i = 0; i < 3; i++)
            {
                var y = top + (bottom - top) * i / 2;
                cr.MoveTo(0, y);
                cr.LineTo(width, y);
            }
            cr.Stroke();
            var points = new List<(double X, double Y)>();
            void DrawSegment()
            {
                if (points.Count == 0) return;
                if (points.Count > 1)
                {
                    cr.MoveTo(points[0].X, bottom);
                    foreach (var point in points) cr.LineTo(point.X, point.Y);
                    cr.LineTo(points[^1].X, bottom);
                    cr.ClosePath();
                    Ink(0.15);
                    cr.Fill();
                    cr.MoveTo(points[0].X, points[0].Y);
                    foreach (var point in points.Skip(1)) cr.LineTo(point.X, point.Y);
                    cr.LineWidth = 1.8;
                    Ink(0.9);
                    cr.Stroke();
                }
                cr.Arc(points[^1].X, points[^1].Y, 2.2, 0, Math.PI * 2);
                Ink(1);
                cr.Fill();
                points.Clear();
            }
            var index = Capacity - history.Count;
            foreach (var sample in history)
            {
                if (sample is { } measured)
                    points.Add((3 + (width - 6d) * index / (Capacity - 1), bottom - Math.Clamp(measured, 0, 1) * (bottom - top)));
                else DrawSegment();
                index++;
            }
            DrawSegment();
        }
    }
}
