using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Atomic.Piano;

internal readonly record struct KeyBounds(PianoNote Note, double X, double Width);

internal static class KeyboardLayout
{
    public static KeyBounds[] AtWidth(double width)
    {
        const int whiteKeys = 52;
        var whiteWidth = width / whiteKeys;
        var blackWidth = 0.58 * whiteWidth;
        var whites = 0;
        var keys = new KeyBounds[PianoNote.Highest - PianoNote.Lowest + 1];
        for (var i = 0; i < keys.Length; i++)
        {
            var note = new PianoNote(PianoNote.Lowest + i);
            keys[i] = note.IsBlack
                ? new(note, whites * whiteWidth - blackWidth / 2, blackWidth)
                : new(note, whites++ * whiteWidth, whiteWidth);
        }
        return keys;
    }

    public const double BlackHeight = 0.63;
    public static double KeyHeight(int height) => Math.Clamp(height * 0.22, 66, 132);

    public static PianoNote? Hit(IReadOnlyList<KeyBounds> keys, int width, int height, double x, double y)
    {
        var keyHeight = KeyHeight(height);
        var top = height - keyHeight;
        if (x < 0 || x >= width || y < top || y >= height)
            return null;
        if (y < top + keyHeight * BlackHeight)
            foreach (var key in keys)
                if (key.Note.IsBlack && x >= key.X && x < key.X + key.Width)
                    return key.Note;
        // The white keys tile the whole row beneath the shorter black keys.
        foreach (var key in keys)
            if (!key.Note.IsBlack && x >= key.X && x < key.X + key.Width)
                return key.Note;
        return null;
    }

}

internal sealed class PianoKeyboard
{
    private readonly Gtk.DrawingArea canvas = Gtk.DrawingArea.New();
    private IReadOnlyList<IReadOnlyList<PianoNote>> steps = [];
    private IReadOnlyList<PianoNote> active = [];
    private Attempt? attempt;
    private MidiRoll? roll;
    private double? previewPosition;
    private IReadOnlyList<PianoNote> previewNotes = [];
    private int completed;
    private int lastWidth;
    private KeyBounds[] keys = [];
    private readonly List<RollBar> bars = [];
    private Exercise? exercise;
    private RollTimeline? timeline;
    private RollScrub? scrub;
    private nint rollContact;
    private RollBar? tappedBar;
    private IReadOnlyList<PianoNote> auditionNotes = [];
    private double displayedStep;
    private double scrollFrom;
    private long scrollStart;
    private bool scrolling;

    public ScreenKeys ScreenKeys { get; } = new();
    public event Action? SeekStarted;
    public event Action<int>? SeekFinished;
    public event Action<int?>? SeekPositionChanged;
    public event Action<IReadOnlyList<PianoNote>>? Audition;

    public PianoKeyboard()
    {
        canvas.ContentHeight = 260;
        canvas.Vexpand = true;
        canvas.Hexpand = true;
        canvas.SetDrawFunc((_, cr, width, height) =>
        {
            // GirCore gives the callback its own reference. Release it before GTK drops the frame.
            using (cr)
                Draw(cr, width, height);
        });
        var pointer = Gtk.EventControllerLegacy.New();
        // The GirCore 0.7 signal cannot unbox GdkEvent. The controller
        // exposes the same event directly during dispatch.
        pointer.OnEvent += (controller, _) => controller.GetCurrentEvent() is { } current && HandlePointer(current);
        canvas.AddController(pointer);
        canvas.OnUnmap += (_, _) => ReleaseContacts();
    }

    private bool HandlePointer(Gdk.Event e)
    {
        const nint Mouse = 0;
        switch (e.GetEventType())
        {
            case Gdk.EventType.TouchBegin:
                return Begin(Contact(e), e);
            case Gdk.EventType.TouchUpdate:
                return Move(Contact(e), e);
            case Gdk.EventType.TouchEnd:
                return End(Contact(e), e);
            case Gdk.EventType.TouchCancel:
                if (scrub is not null && rollContact == Contact(e))
                {
                    CancelScrub();
                    return true;
                }
                return ScreenKeys.End(Contact(e));
            case Gdk.EventType.ButtonPress when !e.GetPointerEmulated() && GetButton(e.Handle) == 1:
                return Begin(Mouse, e);
            case Gdk.EventType.ButtonRelease when !e.GetPointerEmulated() && GetButton(e.Handle) == 1:
                return End(Mouse, e);
            case Gdk.EventType.MotionNotify when !e.GetPointerEmulated():
                return Move(Mouse, e);
            case Gdk.EventType.LeaveNotify:
                ScreenKeys.Move(Mouse, null);
                return false;
            case Gdk.EventType.GrabBroken:
                ReleaseContacts();
                return false;
            default:
                return false;
        }
    }

    // GetCurrentEvent returns a base Gdk.Event wrapper even for button events.
    [DllImport("libgtk-4.so.1", EntryPoint = "gdk_button_event_get_button")]
    private static extern uint GetButton(nint buttonEvent);

    private static nint Contact(Gdk.Event e) => e.GetEventSequence().Handle.DangerousGetHandle();

    public void ReleaseContacts()
    {
        ScreenKeys.ReleaseAll();
        CancelScrub();
    }

    private bool Begin(nint contact, Gdk.Event e)
    {
        if (!LocalPoint(e, out var x, out var y))
            return false;
        var width = canvas.GetWidth();
        var height = canvas.GetHeight();
        var strikeY = height - KeyboardLayout.KeyHeight(height);
        if (x >= 0 && x < width && y >= 0 && y < strikeY)
        {
            if (timeline is null || scrub is not null)
                return false;
            rollContact = contact;
            tappedBar = RollLayout.Hit(bars, x, y, strikeY);
            scrub = new RollScrub(timeline, previewPosition ?? displayedStep, y, e.GetTime(), RollLayout.RowHeight(strikeY));
            return true;
        }
        UpdateLayout(width);
        return ScreenKeys.Begin(contact, KeyboardLayout.Hit(keys, width, height, x, y));
    }

    private bool Move(nint contact, Gdk.Event e)
    {
        if (ScreenKeys.HasContact(contact))
        {
            var width = canvas.GetWidth();
            UpdateLayout(width);
            return ScreenKeys.Move(contact, LocalPoint(e, out var x, out var keyY)
                ? KeyboardLayout.Hit(keys, width, canvas.GetHeight(), x, keyY) : null);
        }
        if (scrub is not { } drag || rollContact != contact || !LocalPoint(e, out _, out var y))
            return false;
        var wasDragging = drag.Dragging;
        var previousStep = drag.Destination;
        var movement = drag.Move(y, e.GetTime());
        if (!movement.Moving)
            return true;
        if (!wasDragging)
            SeekStarted?.Invoke();
        if (!wasDragging || drag.Destination != previousStep)
            SeekPositionChanged?.Invoke(drag.Destination);
        if (!movement.Audible)
            Audition?.Invoke([]);
        else if (movement.CrossedStep is { } step)
            Audition?.Invoke(steps[step]);
        canvas.QueueDraw();
        return true;
    }

    private bool End(nint contact, Gdk.Event e)
    {
        if (ScreenKeys.End(contact))
            return true;
        if (scrub is not { } drag || rollContact != contact)
            return false;
        // In case the display server coalesced the last motion into the release event.
        Move(contact, e);
        scrub = null;
        if (drag.Dragging)
        {
            Audition?.Invoke([]);
            SeekFinished?.Invoke(drag.Destination);
        }
        else if (tappedBar is { } tapped && LocalPoint(e, out var x, out var y) &&
            RollLayout.Hit(bars, x, y, canvas.GetHeight() - KeyboardLayout.KeyHeight(canvas.GetHeight())) == tapped)
        {
            Audition?.Invoke([tapped.Note]);
        }
        tappedBar = null;
        canvas.QueueDraw();
        return true;
    }

    public void CancelScrub()
    {
        var wasDragging = scrub is { Dragging: true };
        scrub = null;
        tappedBar = null;
        Audition?.Invoke([]);
        if (wasDragging)
            SeekPositionChanged?.Invoke(null);
        canvas.QueueDraw();
    }

    public void ShowAudition(IReadOnlyList<PianoNote> notes)
    {
        auditionNotes = notes;
        canvas.QueueDraw();
    }

    private bool LocalPoint(Gdk.Event e, out double x, out double y)
    {
        x = y = 0;
        if (canvas.GetNative() is not { } native || native is not Gtk.Widget widget ||
            !e.GetPosition(out var surfaceX, out var surfaceY) || canvas.GetWidth() <= 0 || canvas.GetHeight() <= 0)
            return false;
        native.GetSurfaceTransform(out var dx, out var dy);
        var surfacePoint = new Graphene.Point { X = (float)(surfaceX - dx), Y = (float)(surfaceY - dy) };
        if (!widget.ComputePoint(canvas, surfacePoint, out var local))
            return false;
        x = local.X;
        y = local.Y;
        return true;
    }

    public Gtk.Widget Widget => canvas;

    public void Update(Practice practice, IReadOnlyList<PianoNote> sounding, Attempt? feedback, bool reset)
    {
        active = sounding;
        attempt = feedback;
        if (!ReferenceEquals(exercise, practice.Exercise))
        {
            exercise = practice.Exercise;
            timeline = exercise.Steps.Count > 0 ? new RollTimeline(exercise) : null;
            steps = exercise.Steps;
            roll = exercise.Roll;
        }
        if (reset)
        {
            completed = practice.Completed;
            displayedStep = completed;
        }
        else if (completed != practice.Completed)
        {
            completed = practice.Completed;
            scrollFrom = displayedStep;
            scrollStart = Stopwatch.GetTimestamp();
            if (!scrolling && canvas.GetMapped())
            {
                scrolling = true;
                canvas.AddTickCallback((_, _) =>
                {
                    var t = Math.Min(1, Stopwatch.GetElapsedTime(scrollStart).TotalMilliseconds / 170);
                    displayedStep = scrollFrom + (completed - scrollFrom) * (1 - Math.Pow(1 - t, 3));
                    if (t >= 1)
                        scrolling = false;
                    canvas.QueueDraw();
                    return scrolling;
                });
            }
            else if (!scrolling)
            {
                displayedStep = completed;
            }
        }
        canvas.QueueDraw();
    }

    public void ShowPreview(double? position, IReadOnlyList<PianoNote> sounding)
    {
        previewPosition = position;
        previewNotes = sounding;
        canvas.QueueDraw();
    }

    private void UpdateLayout(int width)
    {
        if (keys.Length == 0 || width != lastWidth)
        {
            keys = KeyboardLayout.AtWidth(width);
            lastWidth = width;
        }
    }

    private void Draw(Cairo.Context cr, int width, int height)
    {
        UpdateLayout(width);
        var keyHeight = KeyboardLayout.KeyHeight(height);
        var strikeY = height - keyHeight;
        cr.SetSourceRgb(0.069, 0.073, 0.108);
        cr.Paint();

        // Lanes and bars use the very same positions as the keyboard, including
        // the narrower, overlapping black keys.
        cr.Save();
        cr.Rectangle(0, 0, width, strikeY);
        cr.Clip();
        foreach (var key in keys)
        {
            if (key.Note.IsBlack)
            {
                cr.SetSourceRgb(0.091, 0.098, 0.146);
                cr.Rectangle(key.X, 0, key.Width, strikeY);
                cr.Fill();
            }
            else if (key.Note.Midi % 12 == 0)
            {
                cr.SetSourceRgb(0.19, 0.19, 0.28);
                cr.Rectangle(key.X, 0, 1, strikeY);
                cr.Fill();
            }
        }
        cr.SelectFontFace("Sans", Cairo.FontSlant.Normal, Cairo.FontWeight.Bold);
        var dragging = scrub is { Dragging: true };
        var position = dragging ? scrub!.Position : previewPosition ?? displayedStep;
        var markedStep = dragging ? scrub!.Destination : previewPosition is null ? completed : (int)position;
        RollLayout.Arrange(bars, steps, keys, roll, position, strikeY);
        foreach (var bar in bars)
        {
            SetHandColour(cr, bar.Hand, bar.Step == markedStep);
            RoundedRectangle(cr, bar.X, bar.Top, bar.Width, bar.Bottom - bar.Top, 3);
            cr.Fill();
        }
        cr.Restore();
        cr.SetSourceRgb(0.69, 0.55, 0.97);
        cr.Rectangle(0, strikeY - 1, width, 1);
        cr.Fill();

        foreach (var key in keys)
            if (!key.Note.IsBlack)
                DrawKey(cr, key, strikeY, keyHeight);
        foreach (var key in keys)
            if (key.Note.IsBlack)
                DrawKey(cr, key, strikeY, keyHeight * KeyboardLayout.BlackHeight);
    }

    private void DrawKey(Cairo.Context cr, KeyBounds key, double top, double height)
    {
        var note = key.Note;
        var targetIndex = -1;
        if (completed < steps.Count)
            for (var i = 0; i < steps[completed].Count; i++)
                if (steps[completed][i] == note)
                {
                    targetIndex = i;
                    break;
                }
        var heard = active.Contains(note);
        var judged = heard && attempt is { } last && last.Heard.Contains(note);
        if (auditionNotes.Contains(note) || (previewPosition is not null && previewNotes.Contains(note)))
            cr.SetSourceRgb(0.34, 0.80, 0.86);
        else if (previewPosition is not null || scrub is { Dragging: true })
            SetKeyColour(cr, note);
        else if (judged && !attempt!.Expected.Contains(note))
            cr.SetSourceRgb(0.94, 0.39, 0.45);
        else if (judged)
            cr.SetSourceRgb(0.34, 0.80, 0.86);
        else if (targetIndex >= 0)
            SetHandColour(cr, roll?.Hands[completed][targetIndex] ?? PianoHand.Unknown, bright: true);
        else if (heard)
            cr.SetSourceRgb(0.55, 0.61, 0.79);
        else
            SetKeyColour(cr, note);
        RoundedRectangle(cr, key.X + 0.5, top + 1, key.Width - 1, height - 2, note.IsBlack ? 2 : 3);
        cr.Fill();

        if (!note.IsBlack && note.Midi % 12 == 0 && key.Width >= 12)
        {
            cr.SetSourceRgb(0.12, 0.13, 0.20);
            cr.SetFontSize(9);
            var text = note.ToString();
            cr.TextExtents(text, out var extents);
            cr.MoveTo(key.X + (key.Width - extents.Width) / 2 - extents.XBearing, top + height - 9);
            cr.ShowText(text);
        }
    }

    private static void SetHandColour(Cairo.Context cr, PianoHand hand, bool bright)
    {
        var (r, g, b) = (hand, bright) switch
        {
            (PianoHand.Right, true) => (0.47, 0.90, 0.64),
            (PianoHand.Right, false) => (0.18, 0.66, 0.40),
            (PianoHand.Left, true) => (0.49, 0.72, 1.0),
            (PianoHand.Left, false) => (0.24, 0.50, 0.87),
            (_, true) => (0.72, 0.58, 1.0),
            _ => (0.44, 0.32, 0.76),
        };
        cr.SetSourceRgb(r, g, b);
    }

    private static void SetKeyColour(Cairo.Context cr, PianoNote note)
    {
        if (note.IsBlack)
            cr.SetSourceRgb(0.145, 0.158, 0.22);
        else
            cr.SetSourceRgb(0.93, 0.94, 0.98);
    }

    private static void RoundedRectangle(Cairo.Context cr, double x, double y, double w, double h, double radius)
    {
        radius = Math.Min(radius, Math.Min(w, h) / 2);
        cr.NewSubPath();
        cr.Arc(x + w - radius, y + radius, radius, -Math.PI / 2, 0);
        cr.Arc(x + w - radius, y + h - radius, radius, 0, Math.PI / 2);
        cr.Arc(x + radius, y + h - radius, radius, Math.PI / 2, Math.PI);
        cr.Arc(x + radius, y + radius, radius, Math.PI, 3 * Math.PI / 2);
        cr.ClosePath();
    }
}
