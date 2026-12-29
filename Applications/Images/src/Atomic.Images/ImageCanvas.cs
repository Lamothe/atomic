namespace Atomic.Images;

internal sealed class ImageCanvas
{
    private readonly Gtk.DrawingArea area = Gtk.DrawingArea.New();
    private readonly Gtk.Viewport viewport = Gtk.Viewport.New(null, null);
    public Gtk.ScrolledWindow Widget { get; } = Gtk.ScrolledWindow.New();
    private readonly Gtk.Adjustment horizontal;
    private readonly Gtk.Adjustment vertical;
    private ImageDocument? document;
    private Stroke? pending;
    private Point anchor;
    private ImageViewport dragViewport;
    private double? zoom;
    private (Point Image, Point Focus)? zoomAnchor;
    private bool zoomAnchorQueued;
    private Point? pointer;
    private Tool tool;

    public ImageCanvas(Action edited)
    {
        Widget.Vexpand = true;
        Widget.Hexpand = true;
        viewport.SetChild(area);
        Widget.SetChild(viewport);
        horizontal = Widget.GetHadjustment();
        vertical = Widget.GetVadjustment();
        horizontal.OnChanged += (_, _) => QueueZoomAnchor();
        vertical.OnChanged += (_, _) => QueueZoomAnchor();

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
            var point = view.ToImage(new(args.StartX, args.StartY));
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

        var motion = Gtk.EventControllerMotion.New();
        motion.OnEnter += (_, args) => pointer = new(args.X, args.Y);
        motion.OnMotion += (_, args) => pointer = new(args.X, args.Y);
        motion.OnLeave += (_, _) => pointer = null;
        viewport.AddController(motion);

        var wheel = Gtk.EventControllerScroll.New(Gtk.EventControllerScrollFlags.Vertical);
        wheel.OnScroll += (_, args) =>
        {
            if (document is not { } image || args.Dy == 0)
                return false;
            var width = viewport.GetWidth();
            var height = viewport.GetHeight();
            if (pending is null && width > 0 && height > 0)
            {
                var fit = ImageViewport.FitScale(image.Width, image.Height, width, height);
                var steps = wheel.GetUnit() == Gdk.ScrollUnit.Surface ? args.Dy / 40 : args.Dy;
                ZoomAt(ImageViewport.WheelScale(zoom ?? fit, fit, steps), pointer ?? Centre);
            }
            return true;
        };
        viewport.AddController(wheel);
        Resize();
    }

    public void SetImage(ImageDocument? image)
    {
        document = image;
        Fit();
    }

    public void Fit()
    {
        CancelStroke();
        zoom = null;
        zoomAnchor = null;
        Resize();
    }

    public void ActualSize()
    {
        CancelStroke();
        ZoomAt(1, Centre);
    }

    private Point Centre => new(viewport.GetWidth() / 2d, viewport.GetHeight() / 2d);

    private void ZoomAt(double scale, Point focus)
    {
        var width = viewport.GetWidth();
        var height = viewport.GetHeight();
        if (document is null || scale == zoom || width <= 0 || height <= 0)
            return;

        var view = GetViewport(width, height);
        // Consecutive wheel events can arrive before GTK has resized the canvas.
        var offset = zoomAnchor is { } previous
            ? view.ScrollOffset(previous.Image, previous.Focus, width, height)
            : new Point(horizontal.Value, vertical.Value);
        zoomAnchor = (view.ToImage(new(focus.X + offset.X, focus.Y + offset.Y)), focus);
        zoom = scale;
        Resize();
        ApplyZoomAnchor();
    }

    private void QueueZoomAnchor()
    {
        if (zoomAnchor is null || zoomAnchorQueued)
            return;
        zoomAnchorQueued = true;
        // Adjustments change during allocation; move the viewport once GTK returns to the main loop.
        GLib.Functions.IdleAdd(200, () =>
        {
            zoomAnchorQueued = false;
            ApplyZoomAnchor();
            return false;
        });
    }

    private void ApplyZoomAnchor()
    {
        if (zoomAnchor is not { } target)
            return;

        // Wait until GtkViewport has updated both scrollbar ranges for the new canvas size.
        var width = (int)horizontal.PageSize;
        var height = (int)vertical.PageSize;
        var view = GetViewport(width, height);
        if (horizontal.Upper != view.Width || vertical.Upper != view.Height)
            return;

        zoomAnchor = null;
        var offset = view.ScrollOffset(target.Image, target.Focus, width, height);
        horizontal.Value = offset.X;
        vertical.Value = offset.Y;
    }

    public void SetTool(Tool selected)
    {
        CancelStroke();
        tool = selected;
        area.SetCursorFromName(tool == Tool.View ? null : "crosshair");
    }

    private void Resize()
    {
        var policy = zoom is null ? Gtk.PolicyType.Never : Gtk.PolicyType.Automatic;
        Widget.SetPolicy(policy, policy);
        var size = zoom is not null ? GetViewport(0, 0) : default;
        area.SetContentWidth(size.Width);
        area.SetContentHeight(size.Height);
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
        var point = dragViewport.ToImage(new(anchor.X + dx, anchor.Y + dy));
        if (point != pending.Points[^1])
            pending.Points.Add(point);
        Refresh();
    }

    private ImageViewport GetViewport(int width, int height) =>
        ImageViewport.Create(document!.Width, document.Height, width, height, zoom);
}
