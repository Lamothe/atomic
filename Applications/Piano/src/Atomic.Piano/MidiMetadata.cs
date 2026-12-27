using System.Text;

namespace Atomic.Piano;

internal sealed record MidiMetadata(string? Title = null, string? Composer = null, string? Notes = null, Uri? Source = null, string? Copyright = null);

/// <summary>Reads Standard MIDI File text events without assuming a proprietary composer field.</summary>
internal sealed class MidiMetadataReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly List<string> notes = [];
    private string? title;
    private string? composer;
    private string? copyright;
    private Uri? source;

    public MidiMetadata Build(string sequenceName)
    {
        // FF 03 is a sequence name only on the first track. Ignore obvious part names.
        if (title is null && sequenceName.Length > 0 && PianoHandLabel.FromTrackName(sequenceName) == PianoHand.Unknown &&
            !sequenceName.StartsWith("Track ", StringComparison.OrdinalIgnoreCase) &&
            !new[] { "Piano", "Tempo", "Tempo Track", "Conductor", "Conductor Track", "Untitled" }.Contains(sequenceName, StringComparer.OrdinalIgnoreCase))
            title = sequenceName;
        return new(title, composer, notes.Count > 0 ? string.Join('\n', notes) : null, source, copyright);
    }

    public void Add(byte kind, ReadOnlySpan<byte> data)
    {
        var text = Decode(data);
        if (text.Length == 0)
            return;
        if (kind == 0x02)
        {
            copyright ??= text;
            return;
        }
        var separator = text.IndexOf(':');
        if (separator is > 0 and < 20 && text[(separator + 1)..].Trim() is { Length: > 0 } value)
        {
            switch (text[..separator].Trim().ToLowerInvariant())
            {
                case "title" or "song" or "song title": title ??= SingleLine(value); return;
                case "composer" or "composed by": composer ??= SingleLine(value); return;
                case "source" or "url":
                    if (Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme is "https" or "http")
                        source ??= link;
                    return;
                case "notes" or "comment" or "comments" or "description": AddNote(value); return;
            }
        }
        AddNote(text);
    }

    private void AddNote(string text)
    {
        if (notes.Count < 8 && !notes.Contains(text, StringComparer.Ordinal))
            notes.Add(text);
    }

    public static string Decode(ReadOnlySpan<byte> data, int limit = 2048)
    {
        // Very old files commonly store unmarked, single-byte text. Fit the text in the UI.
        if (data.Length > limit)
        {
            var end = limit;
            while (end > 0 && (data[end] & 0xc0) == 0x80)
                end--;
            data = data[..end];
        }
        string text;
        try { text = StrictUtf8.GetString(data); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(data); }
        return new string(text.Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray()).Trim().TrimStart('\uFEFF');
    }

    public static string SingleLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
