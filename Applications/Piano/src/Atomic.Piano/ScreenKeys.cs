namespace Atomic.Piano;

/// <summary>Keeps independent mouse and touch contacts, sharing a voice when they hold the same key.</summary>
internal sealed class ScreenKeys
{
    private readonly Dictionary<nint, PianoNote?> contacts = [];
    private readonly HashSet<PianoNote> struck = [];

    public event Action<PianoNote, bool>? KeyChanged;
    public PianoNote[] Held => contacts.Values.OfType<PianoNote>().Distinct().OrderBy(n => n.Midi).ToArray();
    public bool HasContact(nint contact) => contacts.ContainsKey(contact);
    public bool IsHeld(PianoNote note) => contacts.ContainsValue(note);

    public bool Begin(nint contact, PianoNote? note)
    {
        if (note is null || !contacts.TryAdd(contact, null))
            return false;
        Move(contact, note);
        return true;
    }

    public bool Move(nint contact, PianoNote? note)
    {
        if (!contacts.TryGetValue(contact, out var previous))
            return false;
        if (previous == note)
            return true;

        var firstHolder = note is not null && !contacts.ContainsValue(note);
        contacts[contact] = note;
        if (previous is { } released && !contacts.ContainsValue(released))
            KeyChanged?.Invoke(released, false);
        if (firstHolder && note is { } pressed)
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
