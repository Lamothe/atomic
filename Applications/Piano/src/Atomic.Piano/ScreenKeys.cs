namespace Atomic.Piano;

/// <summary>Keeps independent mouse and touch contacts, sharing a voice when they hold the same key.</summary>
internal sealed class ScreenKeys
{
    private readonly record struct Target(PianoNote Note, int Articulation);
    private readonly Dictionary<nint, Target?> contacts = [];
    private readonly HashSet<PianoNote> struck = [];

    public event Action<PianoNote, bool>? KeyChanged;
    public PianoNote[] Held => contacts.Values.Where(t => t.HasValue).Select(t => t!.Value.Note).Distinct().OrderBy(n => n.Midi).ToArray();
    public bool HasContact(nint contact) => contacts.ContainsKey(contact);
    public bool IsHeld(PianoNote note) => contacts.Values.Any(t => t?.Note == note);
    public bool IsHeld(PianoNote note, int articulation) => contacts.ContainsValue(new Target(note, articulation));

    public bool Begin(nint contact, PianoNote? note, int articulation = 0, bool allowEmpty = false)
    {
        if ((note is null && !allowEmpty) || !contacts.TryAdd(contact, null))
            return false;
        Move(contact, note, articulation);
        return true;
    }

    public bool Move(nint contact, PianoNote? note, int articulation = 0)
    {
        if (!contacts.TryGetValue(contact, out var previous))
            return false;
        Target? next = note is { } key ? new(key, articulation) : null;
        if (previous == next)
            return true;

        var newStrike = note is not null && !contacts.Any(pair => pair.Key != contact && pair.Value?.Note == note);
        contacts[contact] = next;
        if (previous is { } released && released.Note != note && !IsHeld(released.Note))
            KeyChanged?.Invoke(released.Note, false);
        if (newStrike && note is { } pressed)
        {
            struck.Add(pressed);
            KeyChanged?.Invoke(pressed, true);
        }
        return true;
    }

    public bool End(nint contact)
    {
        if (!Move(contact, null))
            return false;
        contacts.Remove(contact);
        return true;
    }

    public void ReleaseAll()
    {
        var held = Held;
        contacts.Clear();
        foreach (var note in held)
            KeyChanged?.Invoke(note, false);
    }

    public PianoNote[] TakeStruck()
    {
        var notes = struck.OrderBy(n => n.Midi).ToArray();
        struck.Clear();
        return notes;
    }
}
