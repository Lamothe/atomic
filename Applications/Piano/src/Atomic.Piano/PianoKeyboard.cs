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
    private readonly Gtk.Box body = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
    private readonly BarNavigator navigator = new();
    private int? barSeek;
    private readonly Gtk.Overlay canvas = Gtk.Overlay.New();
    private readonly Gtk.Picture picture = Gtk.Picture.New();
    private int frameWidth;
    private int frameHeight;
    private Gsk.RenderNode? lanes;
    private Gsk.RenderNode? keyFaces;
    private bool keyFacesDirty = true;
    private IReadOnlyList<IReadOnlyList<PianoNote>> steps = [];
    private IReadOnlyList<PianoNote> active = [];
    private Attempt? attempt;
    private MidiRoll? roll;
    private PreviewFrame? previewFrame;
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
        var sizing = Gtk.DrawingArea.New();
        sizing.ContentHeight = 260;
        sizing.OnResize += (_, args) =>
        {
            if (args.Width == frameWidth && args.Height == frameHeight)
                return;
            frameWidth = args.Width;
            frameHeight = args.Height;
            navigator.BottomMargin = (int)Math.Round(KeyboardLayout.KeyHeight(frameHeight));
            ReleaseNodes();
            DrawFrame();
        };
        canvas.Vexpand = true;
        canvas.Hexpand = true;
        canvas.Child = sizing;
        body.Append(canvas);
        body.Append(navigator.Widget);
        navigator.SeekStarted += () =>
        {
            CancelScrub();
            SeekStarted?.Invoke();
        };
        navigator.SeekMoved += step =>
        {
            barSeek = step;
            keyFacesDirty = true;
            SeekPositionChanged?.Invoke(step);
            DrawFrame();
        };
        navigator.SeekFinished += step =>
        {
            barSeek = null;
            keyFacesDirty = true;
            SeekFinished?.Invoke(step);
        };
        navigator.SeekCancelled += () =>
        {
            barSeek = null;
            keyFacesDirty = true;
            SeekPositionChanged?.Invoke(null);
            DrawFrame();
        };
        picture.CanShrink = true;
        picture.CanTarget = false;
        picture.ContentFit = Gtk.ContentFit.Fill;
        canvas.AddOverlay(picture);
        canvas.SetMeasureOverlay(picture, false);
        var pointer = Gtk.EventControllerLegacy.New();
        // The GirCore 0.7 signal cannot unbox GdkEvent. The controller
        // exposes the same event directly during dispatch.
        pointer.OnEvent += (controller, _) => controller.GetCurrentEvent() is { } current && HandlePointer(current);
        canvas.AddController(pointer);
        canvas.OnMap += (_, _) => DrawFrame();
        canvas.OnUnmap += (_, _) =>
        {
            ReleaseContacts();
            ReleaseNodes();
            picture.SetPaintable(null);
        };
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
        navigator.Cancel();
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
            if (timeline is null || scrub is not null || barSeek is not null)
                return false;
            rollContact = contact;
            tappedBar = RollLayout.Hit(bars, x, y, strikeY);
            var start = previewFrame is { } frame ? timeline.StepAtRow(timeline.RowAtSongTime(frame.SongSeconds)) : displayedStep;
            scrub = new RollScrub(timeline, start, y, e.GetTime(), RollLayout.RowHeight(strikeY));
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
        {
            keyFacesDirty = true;
            SeekStarted?.Invoke();
        }
        if (!wasDragging || drag.Destination != previousStep)
            SeekPositionChanged?.Invoke(drag.Destination);
        if (!movement.Audible)
            Audition?.Invoke([]);
        else if (movement.CrossedStep is { } step)
            Audition?.Invoke(steps[step]);
        DrawFrame();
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
            keyFacesDirty = true;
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
        DrawFrame();
        return true;
    }

    public void CancelScrub()
    {
        var wasDragging = scrub is { Dragging: true };
        scrub = null;
        tappedBar = null;
        Audition?.Invoke([]);
        if (wasDragging)
        {
            keyFacesDirty = true;
            SeekPositionChanged?.Invoke(null);
        }
        DrawFrame();
    }

    public void ShowAudition(IReadOnlyList<PianoNote> notes)
    {
        if (!auditionNotes.SequenceEqual(notes))
            keyFacesDirty = true;
        auditionNotes = notes;
        DrawFrame();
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

    public Gtk.Widget Widget => body;

    public void SetBars(MidiBarNavigation? bars) => navigator.SetSong(bars);

    public void Update(Practice practice, IReadOnlyList<PianoNote> sounding, Attempt? feedback, bool reset)
    {
        keyFacesDirty |= completed != practice.Completed || !ReferenceEquals(exercise, practice.Exercise) ||
            !ReferenceEquals(attempt, feedback) || !active.SequenceEqual(sounding);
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
                    DrawFrame();
                    return scrolling;
                });
            }
            else if (!scrolling)
            {
                displayedStep = completed;
            }
        }
        DrawFrame();
    }

    public void ShowPreview(PreviewFrame? frame)
    {
        if (ReferenceEquals(previewFrame, frame))
            return;
        keyFacesDirty |= (previewFrame is null) != (frame is null) ||
            !(previewFrame?.Held ?? []).SequenceEqual(frame?.Held ?? []);
        previewFrame = frame;
        DrawFrame();
    }

    private void UpdateLayout(int width)
    {
        if (keys.Length == 0 || width != lastWidth)
        {
            keys = KeyboardLayout.AtWidth(width);
            lastWidth = width;
        }
    }

    private void ReleaseNodes()
    {
        lanes?.Unref();
        lanes = null;
        keyFaces?.Unref();
        keyFaces = null;
        keyFacesDirty = true;
    }

    private void DrawFrame()
    {
        if (!canvas.GetMapped() || frameWidth <= 0 || frameHeight <= 0)
            return;
        UpdateLayout(frameWidth);
        var keyHeight = KeyboardLayout.KeyHeight(frameHeight);
        var strikeY = frameHeight - keyHeight;
        using var bounds = new Graphene.Rect();
        lanes ??= BuildLanes(bounds, strikeY);
        if (keyFacesDirty)
        {
            keyFaces?.Unref();
            keyFaces = BuildKeys(bounds, strikeY, keyHeight);
            keyFacesDirty = false;
        }

        // GTK can render these solid-colour nodes directly, without rasterising and
        // uploading a full-size Cairo surface for each movement of the note roll.
        using var snapshot = Gtk.Snapshot.New();
        if (lanes is not null)
            snapshot.AppendNode(lanes);
        bounds.Init(0, 0, frameWidth, (float)(strikeY - 1));
        snapshot.PushClip(bounds);
        var dragging = barSeek is not null || scrub is { Dragging: true };
        var position = barSeek ?? (dragging ? scrub!.Position : previewFrame?.Step ?? displayedStep);
        var markedStep = barSeek ?? (dragging ? scrub!.Destination : previewFrame?.Step ?? completed);
        navigator.ShowPosition(markedStep, dragging ? null : previewFrame?.SongSeconds);
        if (!dragging && previewFrame is { } frame && exercise is { } song)
            RollLayout.ArrangePlayback(bars, song, keys, frame, strikeY);
        else
            RollLayout.Arrange(bars, steps, keys, roll, position, strikeY);
        foreach (var bar in bars)
            AddRectangle(snapshot, bounds, HandColour(bar.Hand, bar.Held || bar.Step == markedStep), bar.X, bar.Top, bar.Width, bar.Bottom - bar.Top);
        snapshot.Pop();
        if (keyFaces is not null)
            snapshot.AppendNode(keyFaces);
        using var size = new Graphene.Size { Width = frameWidth, Height = frameHeight };
        using var paintable = snapshot.ToPaintable(size);
        picture.SetPaintable(paintable);
    }

    private Gsk.RenderNode? BuildLanes(Graphene.Rect bounds, double strikeY)
    {
        using var snapshot = Gtk.Snapshot.New();
        AddRectangle(snapshot, bounds, Palette.Background, 0, 0, frameWidth, frameHeight);
        foreach (var key in keys)
            if (key.Note.IsBlack)
                AddRectangle(snapshot, bounds, Palette.Lane, key.X, 0, key.Width, strikeY);
            else if (key.Note.Midi % 12 == 0)
                AddRectangle(snapshot, bounds, Palette.Octave, key.X, 0, 1, strikeY);
        AddRectangle(snapshot, bounds, Palette.StrikeLine, 0, strikeY - 1, frameWidth, 1);
        return snapshot.ToNode();
    }

    private Gsk.RenderNode? BuildKeys(Graphene.Rect bounds, double top, double height)
    {
        using var snapshot = Gtk.Snapshot.New();
        using var offset = new Graphene.Point();
        using var font = Pango.FontDescription.FromString("Sans Bold 7");
        foreach (var key in keys)
        {
            if (key.Note.IsBlack)
                continue;
            AddRectangle(snapshot, bounds, KeyColour(key.Note), key.X + 0.5, top + 1, key.Width - 1, height - 2);
            if (key.Note.Midi % 12 != 0 || key.Width < 12)
                continue;
            using var text = canvas.CreatePangoLayout(key.Note.ToString());
            text.SetFontDescription(font);
            text.GetPixelSize(out var width, out var textHeight);
            offset.X = (float)(key.X + (key.Width - width) / 2);
            offset.Y = (float)(top + height - textHeight - 6);
            snapshot.Save();
            snapshot.Translate(offset);
            snapshot.AppendLayout(text, Palette.Label);
            snapshot.Restore();
        }
        foreach (var key in keys)
            if (key.Note.IsBlack)
                AddRectangle(snapshot, bounds, KeyColour(key.Note), key.X + 0.5, top + 1, key.Width - 1, height * KeyboardLayout.BlackHeight - 2);
        return snapshot.ToNode();
    }

    private Gdk.RGBA KeyColour(PianoNote note)
    {
        var normal = note.IsBlack ? Palette.BlackKey : Palette.WhiteKey;
        if (auditionNotes.Contains(note) || (previewFrame is { } frame && frame.Held.Any(key => key.Note == note)))
            return Palette.Sounding;
        if (previewFrame is not null || barSeek is not null || scrub is { Dragging: true })
            return normal;
        var heard = active.Contains(note);
        if (heard && attempt is { } last && last.Heard.Contains(note))
            return last.Expected.Contains(note) ? Palette.Sounding : Palette.Wrong;
        if (completed < steps.Count)
            for (var i = 0; i < steps[completed].Count; i++)
                if (steps[completed][i] == note)
                    return HandColour(roll?.Hands[completed][i] ?? PianoHand.Unknown, bright: true);
        return heard ? Palette.Heard : normal;
    }

    private static void AddRectangle(Gtk.Snapshot snapshot, Graphene.Rect bounds, Gdk.RGBA colour, double x, double y, double w, double h)
    {
        bounds.Init((float)x, (float)y, (float)w, (float)h);
        snapshot.AppendColor(colour, bounds);
    }

    private static Gdk.RGBA HandColour(PianoHand hand, bool bright) => (hand, bright) switch
    {
        (PianoHand.Right, true) => Palette.RightBright,
        (PianoHand.Right, false) => Palette.Right,
        (PianoHand.Left, true) => Palette.LeftBright,
        (PianoHand.Left, false) => Palette.Left,
        (_, true) => Palette.UnknownBright,
        _ => Palette.Unknown,
    };

    private static class Palette
    {
        public static readonly Gdk.RGBA Background = Colour(0.069f, 0.073f, 0.108f);
        public static readonly Gdk.RGBA Lane = Colour(0.091f, 0.098f, 0.146f);
        public static readonly Gdk.RGBA Octave = Colour(0.19f, 0.19f, 0.28f);
        public static readonly Gdk.RGBA StrikeLine = Colour(0.69f, 0.55f, 0.97f);
        public static readonly Gdk.RGBA WhiteKey = Colour(0.93f, 0.94f, 0.98f);
        public static readonly Gdk.RGBA BlackKey = Colour(0.145f, 0.158f, 0.22f);
        public static readonly Gdk.RGBA Label = Colour(0.12f, 0.13f, 0.20f);
        public static readonly Gdk.RGBA Sounding = Colour(0.34f, 0.80f, 0.86f);
        public static readonly Gdk.RGBA Wrong = Colour(0.94f, 0.39f, 0.45f);
        public static readonly Gdk.RGBA Heard = Colour(0.55f, 0.61f, 0.79f);
        public static readonly Gdk.RGBA RightBright = Colour(0.47f, 0.90f, 0.64f);
        public static readonly Gdk.RGBA Right = Colour(0.18f, 0.66f, 0.40f);
        public static readonly Gdk.RGBA LeftBright = Colour(0.49f, 0.72f, 1f);
        public static readonly Gdk.RGBA Left = Colour(0.24f, 0.50f, 0.87f);
        public static readonly Gdk.RGBA UnknownBright = Colour(0.72f, 0.58f, 1f);
        public static readonly Gdk.RGBA Unknown = Colour(0.44f, 0.32f, 0.76f);

        private static Gdk.RGBA Colour(float r, float g, float b) => new() { Red = r, Green = g, Blue = b, Alpha = 1 };
    }
}
