namespace Atomic.Piano;

internal readonly record struct KeyboardRange(int First, int Last)
{
    public static KeyboardRange Full => new(PianoNote.Lowest, PianoNote.Highest);

    public static KeyboardRange Around(PianoNote note) => note.Midi < 24
        ? new(PianoNote.Lowest, 48)
        : new(Math.Clamp(12 * note.Octave, 24, 84), Math.Clamp(12 * note.Octave, 24, 84) + 24);

    public static KeyboardRange AroundStep(IReadOnlyList<PianoNote> step)
    {
        if (step.Count == 0)
            return Around(new PianoNote(60));
        var lowest = step.Min(note => note.Midi);
        var highest = step.Max(note => note.Midi);
        if (highest - lowest > 24)
            return Full;
        var range = Around(new PianoNote(lowest));
        if (range.Contains(new PianoNote(highest)))
            return range;
        var first = Math.Clamp(highest - 24, PianoNote.Lowest, 84);
        return new(first, first + 24);
    }

    public bool Contains(PianoNote note) => note.Midi >= First && note.Midi <= Last;

    public IEnumerable<KeyBounds> Layout(double width)
    {
        var notes = Enumerable.Range(First, Last - First + 1).Select(midi => new PianoNote(midi)).ToArray();
        var whiteWidth = width / notes.Count(note => !note.IsBlack);
        var blackWidth = 0.58 * whiteWidth;
        var whites = 0;
        foreach (var note in notes)
        {
            yield return note.IsBlack
                ? new(note, whites * whiteWidth - blackWidth / 2, blackWidth)
                : new(note, whites++ * whiteWidth, whiteWidth);
        }
    }
}

internal readonly record struct KeyBounds(PianoNote Note, double X, double Width);

internal sealed class PianoKeyboard
{
    private readonly Gtk.DrawingArea detail = Gtk.DrawingArea.New();
    private readonly Gtk.DrawingArea overview = Gtk.DrawingArea.New();
    private KeyboardRange range = KeyboardRange.Around(new PianoNote(60));
    private IReadOnlyList<PianoNote>? expected;
    private Attempt? sounding;

    public PianoKeyboard()
    {
        detail.ContentHeight = 155;
        overview.ContentHeight = 46;
        detail.SetDrawFunc((_, cr, width, height) => Draw(cr, width, height, range, true));
        overview.SetDrawFunc((_, cr, width, height) => Draw(cr, width, height, KeyboardRange.Full, false));
    }

    public Gtk.Widget Detail => detail;
    public Gtk.Widget Overview => overview;

    public void Update(IReadOnlyList<PianoNote>? target, Attempt? active, bool resetRange)
    {
        if (target is { } step && step.Count > 0 && (resetRange || step.Any(note => !range.Contains(note))))
            range = KeyboardRange.AroundStep(step);
        expected = target;
        sounding = active;
        detail.QueueDraw();
        overview.QueueDraw();
    }

    private void Draw(Cairo.Context cr, int width, int height, KeyboardRange view, bool detailed)
    {
        cr.SetSourceRgb(0.09, 0.11, 0.15);
        cr.Rectangle(0, 0, width, height);
        cr.Fill();
        var keys = view.Layout(width).OrderBy(key => key.Note.IsBlack);
        cr.SelectFontFace("Sans", Cairo.FontSlant.Normal, Cairo.FontWeight.Bold);
        foreach (var key in keys)
        {
            var black = key.Note.IsBlack;
            var keyHeight = height * (black ? 0.62 : 1);
            var gap = detailed ? 1.5 : 0.8;
            var isWrong = sounding is { } wrong && wrong.Heard.Contains(key.Note) && !wrong.Expected.Contains(key.Note);
            var isCorrect = sounding is { } right && right.Heard.Contains(key.Note) && right.Expected.Contains(key.Note);
            var isExpected = expected is not null && expected.Contains(key.Note);
            var marked = true;
            if (isWrong)
                cr.SetSourceRgb(0.84, 0.22, 0.28);
            else if (isExpected)
                cr.SetSourceRgb(0.23, 0.58, 0.97);
            else if (isCorrect)
                cr.SetSourceRgb(0.20, 0.69, 0.47);
            else
            {
                marked = false;
                if (black)
                    cr.SetSourceRgb(0.14, 0.18, 0.25);
                else
                    cr.SetSourceRgb(0.93, 0.95, 0.98);
            }
            var x = key.X + gap / 2;
            var w = Math.Max(0, key.Width - gap);
            RoundedKey(cr, x, 1, w, keyHeight - 2, detailed ? Math.Min(5, w / 2) : 0);
            cr.Fill();

            if (detailed && (marked || (!black && key.Width >= 25)))
            {
                cr.SetSourceRgb(0.05, 0.08, 0.13);
                if (isWrong)
                    cr.SetSourceRgb(1, 1, 1);
                cr.SetFontSize(Math.Max(8, Math.Min(13, (key.Width - 2) / (black ? 2.2 : 1.5))));
                var text = key.Note.ToString();
                cr.TextExtents(text, out var extents);
                cr.MoveTo(key.X + (key.Width - extents.Width) / 2 - extents.XBearing, keyHeight - 14);
                cr.ShowText(text);
            }
        }
    }

    private static void RoundedKey(Cairo.Context cr, double x, double y, double w, double h, double radius)
    {
        if (radius == 0)
        {
            cr.Rectangle(x, y, w, h);
            return;
        }
        cr.MoveTo(x, y);
        cr.LineTo(x + w, y);
        cr.Arc(x + w - radius, y + h - radius, radius, 0, Math.PI / 2);
        cr.Arc(x + radius, y + h - radius, radius, Math.PI / 2, Math.PI);
        cr.ClosePath();
    }
}
