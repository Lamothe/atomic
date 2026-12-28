namespace Atomic.ImageViewer;

internal sealed class ImageCanvas
{
    private readonly Gtk.DrawingArea area = Gtk.DrawingArea.New();
    public Gtk.ScrolledWindow Widget { get; } = Gtk.ScrolledWindow.New();
    private ImageDocument? document;
    private Stroke? pending;
    private Point anchor;
    private Viewport dragViewport;
    private bool fit = true;
    private Tool tool;

    public ImageCanvas(Action edited)
    {
        Widget.Vexpand = true;
        Widget.Hexpand = true;
        Widget.SetChild(area);
        area.AddCssClass("image-canvas");
        area.SetDrawFunc((_, context, width, height) =>
        {
            if (document is null)
                return;
            var view = GetViewport(width, height);
            context.Save();
            context.Translate(view.X, view.Y);
            context.Scale(view.Scale, view.Scale);
            document.Draw(context, pending);
            context.Restore();
        });
        var drag = Gtk.GestureDrag.New();
        drag.SetButton(1);
        drag.OnDragBegin += (_, args) =>
        {
            if (tool == Tool.View || document is null)
                return;
            var view = GetViewport(area.GetWidth(), area.GetHeight());
            var point = view.ToImage(args.StartX, args.StartY);
            if (point.X < 0 || point.Y < 0 || point.X >= document.Width || point.Y >= document.Height)
                return;
            drag.SetState(Gtk.EventSequenceState.Claimed);
            anchor = new(args.StartX, args.StartY);
            dragViewport = view;
            pending = new(tool, (tool == Tool.Redact ? 26 : 20) / view.Scale, [point]);
            area.QueueDraw();
        };
        drag.OnDragUpdate += (_, args) => Extend(args.OffsetX, args.OffsetY);
        drag.OnDragEnd += (_, args) =>
        {
            if (pending is null || document is null)
                return;
            Extend(args.OffsetX, args.OffsetY);
            document.Add(pending);
            pending = null;
            edited();
        };
        drag.OnCancel += (_, _) => CancelStroke();
        area.AddController(drag);
        Resize();
    }

    public void SetImage(ImageDocument? image)
    {
        CancelStroke();
        document = image;
        Resize();
    }

    public void SetTool(Tool selected)
    {
        CancelStroke();
        tool = selected;
        area.SetCursorFromName(tool == Tool.View ? null : "crosshair");
    }

    public void SetFit(bool enabled)
    {
        CancelStroke();
        fit = enabled;
        Resize();
    }

    private void Resize()
    {
        var policy = fit ? Gtk.PolicyType.Never : Gtk.PolicyType.Automatic;
        Widget.SetPolicy(policy, policy);
        area.SetContentWidth(fit ? 0 : document?.Width ?? 0);
        area.SetContentHeight(fit ? 0 : document?.Height ?? 0);
        Refresh();
    }

    public void Refresh() => area.QueueDraw();

    private void CancelStroke()
    {
        pending = null;
        Refresh();
    }

    private void Extend(double dx, double dy)
    {
        if (pending is null)
            return;
        var point = dragViewport.ToImage(anchor.X + dx, anchor.Y + dy);
        if (point != pending.Points[^1])
            pending.Points.Add(point);
        Refresh();
    }

    private Viewport GetViewport(int width, int height)
    {
        var image = document!;
        var scale = fit ? Math.Clamp(Math.Min((width - 24d) / image.Width, (height - 24d) / image.Height), 0.001, 1) : 1;
        return new((width - image.Width * scale) / 2, (height - image.Height * scale) / 2, scale);
    }

    private readonly record struct Viewport(double X, double Y, double Scale)
    {
        public Point ToImage(double x, double y) => new((x - X) / Scale, (y - Y) / Scale);
    }
}
