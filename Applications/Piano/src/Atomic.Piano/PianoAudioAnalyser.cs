using System.Buffers.Binary;

namespace Atomic.Piano;

/// <summary>PCM-to-attempt pipeline shared by live capture and recorded-audio tests.</summary>
internal sealed class PianoAudioAnalyser
{
    public const int SampleRate = 48_000;
    public const int HopSize = SampleRate / 50;
    public const int HopBytes = HopSize * sizeof(short);
    public const float DefaultGate = 0.0056f;

    private readonly PolyphonicDetector polyphonic = new();
    private readonly NoteTracker tracker = new();
    private readonly float[] window = new float[PolyphonicDetector.WindowSize];
    private int count;

    public void DiscardAttempt() => tracker.DiscardAttempt();

    public AudioFrame Push(ReadOnlySpan<byte> pcm, float gate = DefaultGate)
    {
        if (pcm.Length != HopBytes)
            throw new ArgumentException("Expected one hop of 16-bit mono PCM.", nameof(pcm));

        Array.Copy(window, HopSize, window, 0, window.Length - HopSize);
        var level = ReadHop(pcm, window.AsSpan(^HopSize));
        count = Math.Min(count + HopSize, window.Length);
        var detected = level >= gate && count == window.Length ? polyphonic.Detect(window) : [];
        return tracker.Update(detected, level, gate);
    }

    private static float ReadHop(ReadOnlySpan<byte> bytes, Span<float> destination)
    {
        float sum = 0, power = 0;
        for (var i = 0; i < destination.Length; i++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(bytes[(i * sizeof(short))..]) / 32768f;
            destination[i] = sample;
            sum += sample;
            power += sample * sample;
        }
        var mean = sum / destination.Length;
        return MathF.Sqrt(MathF.Max(0, power / destination.Length - mean * mean));
    }
}
