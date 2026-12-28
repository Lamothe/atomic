using System.Buffers.Binary;

namespace Atomic.Piano;

internal sealed class PianoVoiceMixer
{
    public const int SampleRate = 32_000;
    public const int BlockSize = SampleRate / 100;
    private const int MinStrike = SampleRate * 55 / 1_000;
    private const int Release = SampleRate * 95 / 1_000;
    private const int MaxVoices = 20;
    private static readonly int[] Roots = [21, 24, 30, 36, 42, 48, 54, 60, 66, 72, 78, 84, 90, 96, 102, 105];
    private readonly Dictionary<int, short[]> samples = [];
    private readonly List<Voice> voices = [];
    private readonly float[] mix = new float[BlockSize];

    private sealed class Voice(PianoNote note, short[] data, double rate)
    {
        public PianoNote Note { get; } = note;
        public short[] Data { get; } = data;
        public double Rate { get; } = rate;
        public double Position;
        public int Age;
        public int ReleaseAt = int.MaxValue;
    }

    public bool IsSounding => voices.Count > 0;

    public void Clear() => voices.Clear();

    public void SetKey(PianoNote note, bool pressed)
    {
        foreach (var voice in voices)
            if (voice.Note == note && voice.ReleaseAt == int.MaxValue)
                voice.ReleaseAt = Math.Max(MinStrike, voice.Age);
        if (!pressed)
            return;

        var root = Roots.MinBy(midi => Math.Abs(midi - note.Midi));
        if (!samples.TryGetValue(root, out var data))
        {
            using var stream = typeof(PianoVoiceMixer).Assembly.GetManifestResourceStream($"Atomic.Piano.Instrument.{root}.pcm")
                ?? throw new InvalidOperationException($"Missing piano sample {root}.");
            var raw = new byte[checked((int)stream.Length)];
            stream.ReadExactly(raw);
            data = new short[raw.Length / sizeof(short)];
            for (var i = 0; i < data.Length; i++)
                data[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(i * sizeof(short)));
            samples.Add(root, data);
        }
        if (voices.Count >= MaxVoices)
            voices.RemoveAt(0);
        voices.Add(new Voice(note, data, Math.Pow(2, (note.Midi - root) / 12.0)));
    }

    public void Render(Span<byte> pcm)
    {
        if (pcm.Length != BlockSize * sizeof(short))
            throw new ArgumentException("Expected one playback block.", nameof(pcm));
        Array.Clear(mix);
        for (var v = voices.Count - 1; v >= 0; v--)
        {
            var voice = voices[v];
            for (var i = 0; i < mix.Length; i++, voice.Position += voice.Rate, voice.Age++)
            {
                var index = (int)voice.Position;
                var releasing = voice.Age - voice.ReleaseAt;
                if (index + 1 >= voice.Data.Length || releasing >= Release)
                {
                    voices.RemoveAt(v);
                    break;
                }
                var gain = releasing > 0 ? 1 - (float)releasing / Release : 1;
                var sample = voice.Data[index] + (voice.Data[index + 1] - voice.Data[index]) * (voice.Position - index);
                mix[i] += (float)sample * (0.34f * gain * gain);
            }
        }
        for (var i = 0; i < mix.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm[(i * sizeof(short))..],
                (short)Math.Clamp(mix[i], short.MinValue, short.MaxValue));
    }
}
