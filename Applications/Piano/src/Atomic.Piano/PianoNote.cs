namespace Atomic.Piano;

internal readonly record struct PianoNote
{
    public const int Lowest = 21;
    public const int Highest = 108;
    public int Midi { get; }

    public PianoNote(int midi)
    {
        if (midi is < Lowest or > Highest)
            throw new ArgumentOutOfRangeException(nameof(midi));
        Midi = midi;
    }

    private static readonly string[] Names = ["C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B"];
    public int Octave => Midi / 12 - 1;
    public bool IsBlack => Midi % 12 is 1 or 3 or 6 or 8 or 10;
    public double Frequency => 440 * Math.Pow(2, (Midi - 69) / 12.0);
    public override string ToString() => $"{Names[Midi % 12]}{Octave}";

    public static PianoNote? FromFrequency(double frequency)
    {
        var midi = Math.Round(69 + 12 * Math.Log2(frequency / 440));
        return midi is >= Lowest and <= Highest ? new PianoNote((int)midi) : null;
    }

    public static bool TryParse(ReadOnlySpan<char> text, out PianoNote note)
    {
        note = default;
        if (text.Length is not (2 or 3) || text[^1] is < '0' or > '8')
            return false;
        var pitch = char.ToUpperInvariant(text[0]) switch
        {
            'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11, _ => -2
        };
        if (pitch == -2)
            return false;
        if (text.Length == 3)
        {
            switch (text[1])
            {
                case '#' or '♯': pitch++; break;
                case 'b' or '♭': pitch--; break;
                default: return false;
            }
        }
        var midi = 12 * (text[^1] - '0' + 1) + pitch;
        if (midi is < Lowest or > Highest)
            return false;
        note = new(midi);
        return true;
    }
}
