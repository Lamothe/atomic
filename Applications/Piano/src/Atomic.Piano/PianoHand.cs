namespace Atomic.Piano;

[Flags]
internal enum PianoHand : byte
{
    Unknown = 0,
    Left = 1,
    Right = 2,
    Ambiguous = Left | Right,
}

internal static class PianoHandLabel
{
    public static PianoHand FromTrackName(string name)
    {
        // Track names are hints, not pitch ranges. Only use an explicit hand label.
        var words = new string(name.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var label = $" {string.Join(' ', words)} ";
        var right = Matches("main droite", "right hand", "rh", "r h") || label is " right " or " droite ";
        var left = Matches("main gauche", "left hand", "lh", "l h") || label is " left " or " gauche ";
        // For an explicitly named hand pair, such as "Left and Right Hand", don't guess.
        if ((words.Contains("main") && words.Contains("droite") && words.Contains("gauche")) ||
            (words.Contains("hand") && words.Contains("right") && words.Contains("left")))
            return PianoHand.Unknown;
        return left == right ? PianoHand.Unknown : left ? PianoHand.Left : PianoHand.Right;

        bool Matches(params string[] phrases) => phrases.Any(phrase => label.Contains($" {phrase} ", StringComparison.Ordinal));
    }
}
