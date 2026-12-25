namespace Atomic.Piano;

/// <summary>
/// Detects several piano notes sounding together from one analysis window.
///
/// The spectrum is scanned for the note whose harmonic series best explains
/// what is present. That note's expected harmonic contribution is then
/// subtracted from the spectrum (spectral peeling) and the scan repeats, so
/// quieter harmony notes that share harmonics with a louder note — an octave
/// or a fifth above it, for example — can still be found from what is left.
/// Up to <see cref="MaxNotes"/> simultaneous notes are reported.
/// </summary>
internal sealed class PolyphonicDetector
{
    public const int WindowSize = 8192;
    public const int MaxNotes = 4;

    private const int MaxHarmonic = 8;

    private readonly double[] real = new double[WindowSize];
    private readonly double[] imaginary = new double[WindowSize];
    private readonly double[] residual = new double[WindowSize / 2 + 1];


    public PianoNote[] Detect(ReadOnlySpan<float> samples)
    {
        if (samples.Length != WindowSize)
            throw new ArgumentException("Expected a full pitch analysis window.", nameof(samples));

        var peak = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            if (Math.Abs(sample) > peak)
                peak = Math.Abs(sample);
            real[i] = sample * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1)));
            imaginary[i] = 0;
        }
        if (peak < 1e-5f)
            return [];

        FastFourierTransform(real, imaginary);
        var count = WindowSize / 2 + 1;
        var globalMax = 0.0;
        for (var bin = 0; bin < count; bin++)
        {
            residual[bin] = Math.Sqrt(real[bin] * real[bin] + imaginary[bin] * imaginary[bin]);
            if (bin > 0 && residual[bin] > globalMax)
                globalMax = residual[bin];
        }
        if (globalMax <= 0)
            return [];

        var notes = new List<PianoNote>(MaxNotes);
        double firstScore = 0, firstFundamental = 0;
        for (var iteration = 0; iteration < MaxNotes; iteration++)
        {
            var bestMidi = -1;
            double bestScore = 0, bestFundamental = 0;
            for (var midi = PianoNote.Lowest; midi <= PianoNote.Highest; midi++)
            {
                if (notes.Contains(new PianoNote(midi)))
                    continue;
                var note = new PianoNote(midi);
                var fundamental = MagnitudeAt(note.Frequency);
                if (fundamental < 0.04 * globalMax)
                    continue;

                double score = 0, weights = 0, strongest = fundamental;
                for (var harmonic = 1; harmonic <= MaxHarmonic; harmonic++)
                {
                    var frequency = note.Frequency * harmonic;
                    if (frequency >= PitchDetector.SampleRate / 2.0)
                        break;
                    var magnitude = MagnitudeAt(frequency);
                    if (magnitude > strongest)
                        strongest = magnitude;
                    var weight = 1.0 / Math.Sqrt(harmonic);
                    score += weight * magnitude;
                    weights += weight;
                }
                score /= weights;

                // A candidate whose fundamental is dwarfed by its own
                // harmonics is usually the sub-octave of a note that is
                // really there, not a note in its own right.
                var prominence = strongest > 0 ? fundamental / strongest : 0;
                if (prominence < 0.18)
                    continue;
                if (prominence < 0.4)
                    score *= prominence / 0.4;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMidi = midi;
                    bestFundamental = fundamental;
                }
            }

            if (bestMidi < 0)
                break;
            if (iteration == 0)
            {
                firstScore = bestScore;
                firstFundamental = bestFundamental;
            }
            else if (bestScore < 0.20 * firstScore || bestFundamental < 0.10 * firstFundamental)
            {
                // Nothing left in the spectrum is convincing enough to be
                // another note rather than a leftover harmonic.
                break;
            }

            var picked = new PianoNote(bestMidi);
            notes.Add(picked);
            SubtractHarmonics(picked, bestFundamental);
        }

        notes.Sort((a, b) => a.Midi.CompareTo(b.Midi));
        return [.. notes];
    }

    private double MagnitudeAt(double frequency)
    {
        var binFloat = frequency * WindowSize / PitchDetector.SampleRate;
        var bin = (int)Math.Round(binFloat);
        var value = 0.0;
        for (var offset = -1; offset <= 1; offset++)
        {
            var index = bin + offset;
            if (index is >= 0 and <= WindowSize / 2 && residual[index] > value)
                value = residual[index];
        }
        return value;
    }

    /// <summary>
    /// Removes the picked note's harmonic contribution from the spectrum.
    /// The note's harmonic decay is estimated from its odd harmonics, which
    /// another note an octave above cannot contaminate, and that decay
    /// predicts its contribution at every harmonic. Subtracting the
    /// predicted amount, rather than clearing the bins, leaves any excess
    /// energy at shared harmonics for the next note, while a lone note
    /// leaves almost nothing behind to be mistaken for a second note.
    /// </summary>
    private void SubtractHarmonics(PianoNote note, double fundamental)
    {
        var decay = EstimateDecay(note, fundamental);
        for (var harmonic = 1; harmonic <= 12; harmonic++)
        {
            var frequency = note.Frequency * harmonic;
            if (frequency >= PitchDetector.SampleRate / 2.0)
                break;
            var bin = (int)Math.Round(frequency * WindowSize / PitchDetector.SampleRate);
            var predicted = fundamental * Math.Pow(harmonic, -decay);
            for (var offset = -1; offset <= 1; offset++)
            {
                var index = bin + offset;
                if (index is < 0 or > WindowSize / 2)
                    continue;
                var certainty = offset == 0 ? 1.0 : 0.55;
                residual[index] = Math.Max(0, residual[index] - predicted * certainty * 0.92);
            }
        }
    }

    // Fits the exponent in amplitude ~ harmonic^-exponent to the picked
    // note's odd harmonics (and its fundamental).
    private double EstimateDecay(PianoNote note, double fundamental)
    {
        if (fundamental <= 0)
            return 0.8;
        double numerator = 0, denominator = 0;
        for (var harmonic = 3; harmonic <= 9; harmonic += 2)
        {
            var frequency = note.Frequency * harmonic;
            if (frequency >= PitchDetector.SampleRate / 2.0)
                break;
            var magnitude = MagnitudeAt(frequency);
            if (magnitude < 0.05 * fundamental)
                continue;
            var logHarmonic = Math.Log(harmonic);
            numerator += logHarmonic * Math.Log(fundamental / magnitude);
            denominator += logHarmonic * logHarmonic;
        }
        return denominator > 0
            ? Math.Clamp(numerator / denominator, 0.3, 1.5)
            : 0.8;
    }

    private static void FastFourierTransform(double[] real, double[] imaginary)
    {
        var n = real.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }

        for (var length = 2; length <= n; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var stepReal = Math.Cos(angle);
            var stepImaginary = Math.Sin(angle);
            for (var start = 0; start < n; start += length)
            {
                double blockReal = 1, blockImaginary = 0;
                for (var offset = 0; offset < length / 2; offset++)
                {
                    var even = start + offset;
                    var odd = even + length / 2;
                    var oddReal = real[odd] * blockReal - imaginary[odd] * blockImaginary;
                    var oddImaginary = real[odd] * blockImaginary + imaginary[odd] * blockReal;
                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;
                    (blockReal, blockImaginary) = (blockReal * stepReal - blockImaginary * stepImaginary,
                        blockReal * stepImaginary + blockImaginary * stepReal);
                }
            }
        }
    }
}
