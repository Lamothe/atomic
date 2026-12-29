namespace Atomic.Images;

internal sealed class ImageCanvas
{
    private readonly Gtk.DrawingArea area = Gtk.DrawingArea.New();
    private readonly Gtk.Adjustment horizontal = Gtk.Adjustment.New(0, 0, 0, 0, 0, 0);
    private readonly Gtk.Adjustment vertical = Gtk.Adjustment.New(0, 0, 0, 0, 0, 0);
    public Gtk.Grid Widget { get; } = Gtk.Grid.New();

    private ImageDocument? document;
    private ImageViewport view;
    private int width;
    private int height;
    private bool fitting = true;
    private bool syncingScrollbars;
    private Point? pointer;
    private Tool tool;
    private Point? panOffset;
    private Stroke? pending;
    private Point anchor;
    private ImageViewport dragViewport;

    public ImageCanvas(Action edited)
    {
        area.Vexpand = true;
        area.Hexpand = true;
        Widget.AddCssClass("image-canvas");
        Widget.Attach(area, 0, 0, 1, 1);
        AddScrollbar(horizontal, Gtk.Orientation.Horizontal);
        AddScrollbar(vertical, Gtk.Orientation.Vertical);
        area.OnResize += (_, args) =>
        {
            var dx = (args.Width - width) / 2d;
            var dy = (args.Height - height) / 2d;
            width = args.Width;
            height = args.Height;
            if (document is { } image)
                SetView(fitting ? FitView(image) : view.Translate(dx, dy));
        };
        area.SetDrawFunc((_, context, _, _) =>
        {
            if (document is null)
                return;
            context.Save();
            context.Translate(view.X, view.Y);
            context.Scale(view.Scale, view.Scale);
            document.Draw(context, pending);
            context.Restore();
        });

        var drag = Gtk.GestureDrag.New();
        drag.SetButton(0); // Left drag draws or pans; middle drag always pans.
        drag.OnDragBegin += (_, args) =>
        {
            if (document is null)
                return;
            var button = drag.GetCurrentButton();
            if (button == 2 || (button == 1 && tool == Tool.View))
            {
                if (CanPanX || CanPanY)
                {
                    drag.SetState(Gtk.EventSequenceState.Claimed);
                    panOffset = new Point();
                    UpdateCursor();
                }
                return;
            }
            if (button != 1)
                return;
            anchor = new(args.StartX, args.StartY);
            var point = view.ToImage(anchor);
            if (point.X < 0 || point.Y < 0 || point.X >= document.Width || point.Y >= document.Height)
                return;
            drag.SetState(Gtk.EventSequenceState.Claimed);
            dragViewport = view;
            pending = new(tool, (tool == Tool.Redact ? 26 : 20) / view.Scale, [point]);
            Refresh();
        };
        drag.OnDragUpdate += (_, args) => MoveDrag(args.OffsetX, args.OffsetY);
        drag.OnDragEnd += (_, args) =>
        {
            MoveDrag(args.OffsetX, args.OffsetY);
            if (pending is { } stroke && document is not null)
            {
                document.Add(stroke);
                CancelDrag();
                edited();
            }
            else
                CancelDrag();
        };
        drag.OnCancel += (_, _) => CancelDrag();
        area.AddController(drag);

        var motion = Gtk.EventControllerMotion.New();
        motion.OnEnter += (_, args) => pointer = new(args.X, args.Y);
        motion.OnMotion += (_, args) => pointer = new(args.X, args.Y);
        motion.OnLeave += (_, _) => pointer = null;
        area.AddController(motion);

        var wheel = Gtk.EventControllerScroll.New(Gtk.EventControllerScrollFlags.BothAxes);
        wheel.OnScroll += (_, args) =>
        {
            if (document is not { } image || width <= 0 || height <= 0 || (args.Dx == 0 && args.Dy == 0))
                return false;
            if (pending is not null || panOffset is not null)
                return true;
            var smooth = wheel.GetUnit() == Gdk.ScrollUnit.Surface;
            if (args.Dy != 0)
            {
                var steps = smooth ? args.Dy / 40 : args.Dy;
                var scale = ImageViewport.WheelScale(view.Scale, FitScale(image), steps);
                if (scale != view.Scale)
                    ZoomAt(scale, pointer ?? Centre);
            }
            else if (CanPanX)
                SetView(view.Translate(-args.Dx * (smooth ? 1 : 40), 0));
            return true;
        };
        area.AddController(wheel);
        SetView(default);
    }

    public void SetImage(ImageDocument? image)
    {
        document = image;
        Fit();
    }

    public void Fit()
    {
        fitting = true;
        CancelDrag();
        SetView(document is { } image ? FitView(image) : default);
    }

    public void ActualSize()
    {
        CancelDrag();
        if (document is not null)
            ZoomAt(1, Centre);
    }

    public void SetTool(Tool selected)
    {
        tool = selected;
        CancelDrag();
    }

    public void Refresh() => area.QueueDraw();

    private Point Centre => new(width / 2d, height / 2d);
    private double ScaledWidth => (document?.Width ?? 0) * view.Scale;
    private double ScaledHeight => (document?.Height ?? 0) * view.Scale;
    private bool CanPanX => !fitting && ScaledWidth > width;
    private bool CanPanY => !fitting && ScaledHeight > height;

    private double FitScale(ImageDocument image) => ImageViewport.FitScale(image.Width, image.Height, width, height);

    private ImageViewport FitView(ImageDocument image) =>
        ImageViewport.Centred(image.Width, image.Height, width, height, FitScale(image));

    private void ZoomAt(double scale, Point focus)
    {
        fitting = false;
        SetView(view.ZoomAt(scale, focus));
    }

    private void SetView(ImageViewport next)
    {
        // The drawing area stays viewport-sized. Change position and scale together before queuing a draw.
        view = !fitting && document is { } image ? next.Clamp(image.Width, image.Height, width, height) : next;
        syncingScrollbars = true;
        try
        {
            SyncScrollbar(horizontal, CanPanX ? -view.X : 0, CanPanX ? ScaledWidth : width, width);
            SyncScrollbar(vertical, CanPanY ? -view.Y : 0, CanPanY ? ScaledHeight : height, height);
        }
        finally
        {
            syncingScrollbars = false;
        }
        UpdateCursor();
        Refresh();
    }

    private static void SyncScrollbar(Gtk.Adjustment adjustment, double offset, double content, int page) =>
        adjustment.Configure(offset, 0, content, page * 0.1, page * 0.9, page);

    private void AddScrollbar(Gtk.Adjustment adjustment, Gtk.Orientation orientation)
    {
        var bar = Gtk.Scrollbar.New(orientation, adjustment);
        var horizontalBar = orientation == Gtk.Orientation.Horizontal;
        Widget.Attach(bar, horizontalBar ? 0 : 1, horizontalBar ? 1 : 0, 1, 1);
        adjustment.OnChanged += (_, _) =>
        {
            var scrollable = adjustment.Upper > adjustment.PageSize;
            // Keep the gutter in the layout so crossing a zoom threshold cannot resize the canvas.
            bar.Opacity = scrollable ? 1 : 0;
            bar.Sensitive = scrollable;
        };
        bar.Opacity = 0;
        bar.Sensitive = false;
        adjustment.OnValueChanged += (_, _) =>
        {
            if (syncingScrollbars)
                return;
            if (horizontalBar && CanPanX)
                view = view with { X = -adjustment.Value };
            else if (!horizontalBar && CanPanY)
                view = view with { Y = -adjustment.Value };
            Refresh();
        };
    }

    private void UpdateCursor() => area.SetCursorFromName(panOffset is not null ? "grabbing" : tool != Tool.View
        ? "crosshair" : CanPanX || CanPanY ? "grab" : null);

    private void CancelDrag()
    {
        pending = null;
        panOffset = null;
        UpdateCursor();
        Refresh();
    }

    private void MoveDrag(double dx, double dy)
    {
        if (panOffset is { } previous)
        {
            panOffset = new(dx, dy);
            SetView(view.Translate(CanPanX ? dx - previous.X : 0, CanPanY ? dy - previous.Y : 0));
        }
        else if (pending is { } stroke)
        {
            var point = dragViewport.ToImage(new(anchor.X + dx, anchor.Y + dy));
            if (point != stroke.Points[^1])
                stroke.Points.Add(point);
            Refresh();
        }
    }
}
