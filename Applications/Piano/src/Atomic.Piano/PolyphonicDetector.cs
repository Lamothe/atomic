namespace Atomic.Piano;

/// <summary>
/// Detects several piano notes sounding together from one analysis window.
///
/// The window is DC-removed, Hann-windowed and zero-padded to a 2x FFT for
/// sharper peak interpolation. Only narrow spectral peaks standing well above
/// their local median noise floor are kept, and frames whose tonal peaks do
/// not carry a meaningful share of the spectrum's energy are rejected as
/// noise. The remaining tonal peaks are scanned for the note whose harmonic
/// series best explains them; that note's predicted harmonic contribution is
/// subtracted from the peak list (spectral peeling) and the scan repeats, up
/// to <see cref="MaxNotes"/> simultaneous notes.
/// </summary>
internal sealed class PolyphonicDetector
{
    public const int WindowSize = 8192;
    public const int MaxNotes = Exercise.MaxNotesPerStep;

    private const int FftSize = WindowSize * 2;
    private const int HalfFft = FftSize / 2;
    private const double BinWidth = (double)PianoAudioAnalyser.SampleRate / FftSize;
    private const double MinFrequency = 25.0;
    private const double MaxFrequency = 8_600.0;
    private const int MinBin = (int)(MinFrequency / BinWidth);
    private const int MaxBin = (int)(MaxFrequency / BinWidth);
    private const int FloorHalfWidth = 40;
    private const int FloorGuard = 6;
    private const int MaxHarmonic = 12;
    private const int MaxPeelHarmonic = 18;
    private const double MinRms = 1e-4;
    private const double PeakToFloorRatio = 4.5;
    private const double MinPeakRelativeToMax = 0.025;
    private const double MinTonalEnergyRatio = 0.16;

    private readonly double[] hann = new double[WindowSize];
    private readonly double[] real = new double[FftSize];
    private readonly double[] imaginary = new double[FftSize];
    private readonly double[] magnitude = new double[MaxBin + FloorHalfWidth + 2];
    private readonly double[] floorScratch = new double[FloorHalfWidth * 2];
    private readonly int[] bitReverse = new int[FftSize];
    private readonly double[] stageCos = new double[FftSize - 1];
    private readonly double[] stageSin = new double[FftSize - 1];
    private readonly List<Peak> peaks = new(64);
    private readonly bool[] pickedMask = new bool[PianoNote.Highest + 1];

    private struct Peak(double frequency, double magnitude, bool strong)
    {
        public readonly double Frequency = frequency;
        public readonly bool Strong = strong;
        public double Residual = magnitude;
    }

    public PolyphonicDetector()
    {
        for (var i = 0; i < WindowSize; i++)
            hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1));

        for (int i = 1, j = 0; i < FftSize; i++)
        {
            var bit = FftSize >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            bitReverse[i] = j;
        }

        // Pack twiddle factors for every butterfly stage contiguously.
        for (var length = 2; length <= FftSize; length <<= 1)
        {
            var half = length >> 1;
            var angle = -2 * Math.PI / length;
            for (var offset = 0; offset < half; offset++)
            {
                stageCos[half + offset - 1] = Math.Cos(angle * offset);
                stageSin[half + offset - 1] = Math.Sin(angle * offset);
            }
        }
    }

    public PianoNote[] Detect(ReadOnlySpan<float> samples)
    {
        if (samples.Length != WindowSize)
            throw new ArgumentException("Expected a full pitch analysis window.", nameof(samples));

        // Remove DC offset so microphone bias does not pollute low bins.
        double mean = 0;
        for (var i = 0; i < WindowSize; i++)
            mean += samples[i];
        mean /= WindowSize;

        double sumSquares = 0;
        for (var i = 0; i < WindowSize; i++)
        {
            var centred = samples[i] - mean;
            sumSquares += centred * centred;
            real[i] = centred * hann[i];
            imaginary[i] = 0;
        }
        if (Math.Sqrt(sumSquares / WindowSize) < MinRms)
            return [];

        Array.Clear(real, WindowSize, FftSize - WindowSize);
        Array.Clear(imaginary, WindowSize, FftSize - WindowSize);
        FastFourierTransform();

        var spectrumLimit = Math.Min(HalfFft, MaxBin + FloorHalfWidth + 1);
        double globalMax = 0, totalPower = 0;
        for (var bin = 0; bin <= spectrumLimit; bin++)
        {
            var re = real[bin];
            var im = imaginary[bin];
            var mag = Math.Sqrt(re * re + im * im);
            magnitude[bin] = mag;
            if (bin is >= MinBin and <= MaxBin)
            {
                if (mag > globalMax)
                    globalMax = mag;
                totalPower += mag * mag;
            }
        }
        if (globalMax <= 0 || totalPower <= 0)
            return [];

        ExtractTonalPeaks(globalMax, spectrumLimit, out var tonalPower);
        if (peaks.Count == 0 || tonalPower < MinTonalEnergyRatio * totalPower)
            return [];

        Array.Clear(pickedMask);
        var notes = new List<PianoNote>(MaxNotes);
        double firstScore = 0;
        for (var iteration = 0; iteration < MaxNotes; iteration++)
        {
            var best = default(Candidate);
            for (var midi = PianoNote.Lowest; midi <= PianoNote.Highest; midi++)
            {
                if (pickedMask[midi])
                    continue;
                var candidate = Score(new PianoNote(midi), globalMax, notes);
                if (candidate.Score > best.Score)
                    best = candidate;
            }
            if (best.Score == 0 || (iteration != 0 && best.Score < 0.12 * firstScore))
                break;

            if (iteration == 0)
                firstScore = best.Score;
            pickedMask[best.Note.Midi] = true;
            notes.Add(best.Note);
            SubtractHarmonics(best.Note, best.Fundamental);
        }

        notes.Sort((a, b) => a.Midi.CompareTo(b.Midi));
        return [.. notes];
    }

    private readonly record struct Candidate(PianoNote Note, double Score, double Fundamental);

    private Candidate Score(PianoNote note, double globalMax, List<PianoNote> picked)
    {
        var pitch = note.Frequency;
        var fundamentalIndex = FindBestPeak(pitch, isFundamental: true, out var fit);
        var fundamental = fundamentalIndex >= 0 ? peaks[fundamentalIndex].Residual : 0;
        if (note.Midi >= 48 && fundamental < 0.045 * globalMax)
            return default;

        // A grand piano does not have a universal partial envelope: low keys can
        // have a weaker fundamental than partials 2 and 3. Rank by how much of the
        // spectrum a whole harmonic family explains, including its odd partials.
        var score = fundamental;
        var strongest = fundamental;
        var corroborating = 0;
        var odd = 0;
        var low = 0;
        var independentUpper = 0;
        var available = 0;
        var bassSignature = 0;
        var veryLow = note.Midi < 40;
        var sharedHarmonic = SharedHarmonic(pitch, picked);
        for (var harmonic = 2; harmonic <= MaxHarmonic; harmonic++)
        {
            var frequency = pitch * harmonic;
            if (frequency >= MaxFrequency)
                break;
            available++;
            var index = FindBestPeak(frequency, isFundamental: false, out _, allowWeak: veryLow && harmonic <= 5);
            if (index < 0)
                continue;
            var amplitude = peaks[index].Residual;
            if (amplitude >= Math.Max(0.033 * globalMax, 0.07 * fundamental))
            {
                corroborating++;
                if (harmonic is 2 or 3 or 5 or 7 && amplitude >= 0.08 * globalMax)
                    bassSignature++;
                if ((harmonic & 1) != 0)
                    odd++;
                if (harmonic <= 5)
                    low++;
                if (harmonic <= 5 && amplitude >= Math.Max(0.045 * globalMax, 0.12 * fundamental))
                    independentUpper++;
            }
            score += amplitude / Math.Pow(harmonic, 0.25);
            strongest = Math.Max(strongest, amplitude);
        }

        // Very low keys may have no usable fundamental at a microphone. Require
        // several strong, mutually coprime partials before inferring it.
        if (note.Midi < 48 && fundamental < 0.10 * globalMax)
            return bassSignature == 4 && corroborating >= 5 && sharedHarmonic == 0
                ? new(note, score, 0) : default;
        // A quiet fundamental can sit in the skirts of adjacent chord notes.
        // Use it only if several clear, odd partials confirm the pitch.
        if (!peaks[fundamentalIndex].Strong &&
            !(veryLow && low >= 3 && fundamental >= 0.20 * globalMax) &&
            (note.Midi is < 55 or > 83 || odd < 2 || low < 3 || corroborating < 4))
            return default;
        if (note.Midi < 55 && (corroborating < 3 || odd == 0 || low < 2))
            return default;
        if (note.Midi >= 55 && available > 0 && low == 0 && (note.Midi < 84 || fundamental < 0.50 * globalMax))
            return default;
        if (available == 0 && fundamental < 0.55 * globalMax)
            return default;
        if (fundamental < 0.23 * strongest && (odd < 2 || corroborating < 4))
            return default;
        // A harmonic of a picked note needs extra evidence. A twelfth
        // shares fewer partials than an octave, so one upper peak can suffice.
        if (sharedHarmonic != 0 && (independentUpper < (sharedHarmonic == 3 ? 1 : 2) || fundamental < 0.28 * globalMax))
            return default;

        if (odd >= 2 && corroborating >= 4 && fundamental < 0.40 * strongest)
            score += 0.16 * strongest; // Distinguish a weak fundamental from its louder octave.
        return new(note, score * (0.86 + 0.14 * fit), fundamental);
    }

    private void ExtractTonalPeaks(double globalMax, int spectrumLimit, out double tonalPower)
    {
        peaks.Clear();
        tonalPower = 0;
        var minMagnitude = MinPeakRelativeToMax * globalMax;
        var lastCountedBin = -1;

        for (var bin = MinBin; bin <= MaxBin; bin++)
        {
            var centre = magnitude[bin];
            if (centre < minMagnitude)
                continue;
            if (centre < magnitude[bin - 1] || centre <= magnitude[bin + 1])
                continue;

            var floor = LocalMedianFloor(bin, spectrumLimit);
            var strong = centre >= PeakToFloorRatio * floor;
            if (!strong && centre < 1.55 * floor)
                continue;

            // Parabolic interpolation on log magnitude for sub-bin accuracy.
            var alpha = Math.Log(Math.Max(magnitude[bin - 1], 1e-12));
            var beta = Math.Log(Math.Max(centre, 1e-12));
            var gamma = Math.Log(Math.Max(magnitude[bin + 1], 1e-12));
            var denominator = alpha - 2 * beta + gamma;
            var shift = denominator < 0 ? Math.Clamp(0.5 * (alpha - gamma) / denominator, -0.5, 0.5) : 0;
            var frequency = (bin + shift) * BinWidth;

            var peakPower = 0.0;
            if (strong)
            {
                var start = Math.Max(MinBin, bin - 2);
                var end = Math.Min(MaxBin, bin + 2);
                for (var b = Math.Max(start, lastCountedBin + 1); b <= end; b++)
                    peakPower += magnitude[b] * magnitude[b];
                lastCountedBin = Math.Max(lastCountedBin, end);
                tonalPower += peakPower;
            }

            peaks.Add(new Peak(frequency, centre, strong));
        }
    }

    private double LocalMedianFloor(int centreBin, int spectrumLimit)
    {
        var count = 0;
        var leftStart = Math.Max(MinBin, centreBin - FloorHalfWidth);
        var leftEnd = centreBin - FloorGuard;
        for (var b = leftStart; b <= leftEnd; b++)
            floorScratch[count++] = magnitude[b];

        var rightStart = centreBin + FloorGuard;
        var rightEnd = Math.Min(spectrumLimit, centreBin + FloorHalfWidth);
        for (var b = rightStart; b <= rightEnd; b++)
            floorScratch[count++] = magnitude[b];

        if (count == 0)
            return 0;
        Array.Sort(floorScratch, 0, count);
        var mid = count / 2;
        return (count & 1) == 1
            ? floorScratch[mid]
            : 0.5 * (floorScratch[mid - 1] + floorScratch[mid]);
    }

    private int FindBestPeak(double targetFrequency, bool isFundamental, out double bestWeight, bool allowWeak = false)
    {
        var tolerance = isFundamental
            ? Math.Max(0.025 * targetFrequency, 0.75 * BinWidth)
            : Math.Max(0.028 * targetFrequency, 1.0 * BinWidth);
        var sigma = isFundamental
            ? Math.Max(0.015 * targetFrequency, 0.55 * BinWidth)
            : Math.Max(0.018 * targetFrequency, 0.75 * BinWidth);

        var bestIndex = -1;
        var bestScore = 0.0;
        bestWeight = 0;

        for (var i = 0; i < peaks.Count; i++)
        {
            var residual = peaks[i].Residual;
            if (residual <= 0 || (!isFundamental && !allowWeak && !peaks[i].Strong))
                continue;
            var diff = Math.Abs(peaks[i].Frequency - targetFrequency);
            if (diff > tolerance)
            {
                if (peaks[i].Frequency > targetFrequency + tolerance)
                    break;
                continue;
            }
            var weight = Math.Exp(-0.5 * (diff / sigma) * (diff / sigma));
            var score = residual * weight * (peaks[i].Strong ? 1 : 0.65);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
                bestWeight = weight;
            }
        }
        return bestIndex;
    }

    private static int SharedHarmonic(double frequency, List<PianoNote> picked)
    {
        foreach (var note in picked)
        {
            var ratio = frequency / note.Frequency;
            if (ratio < 1.9)
                continue;
            var nearest = Math.Round(ratio);
            if (nearest is >= 2 and <= MaxPeelHarmonic && Math.Abs(ratio - nearest) / nearest < 0.010)
                return (int)nearest;
        }
        return 0;
    }

    /// <summary>
    /// Removes the picked note's predicted harmonic contribution from the
    /// residual peak list. Decay is fitted from odd harmonics (3, 5, 7, 9),
    /// which an octave above cannot contaminate, leaving excess energy at
    /// shared harmonics for the remaining notes.
    /// </summary>
    private void SubtractHarmonics(PianoNote note, double fundamental)
    {
        var decay = EstimateDecay(note, fundamental);
        var f0 = note.Frequency;
        for (var harmonic = 1; harmonic <= MaxPeelHarmonic; harmonic++)
        {
            var frequency = f0 * harmonic;
            if (frequency >= MaxFrequency)
                break;
            var index = FindBestPeak(frequency, isFundamental: harmonic == 1, out _);
            if (index < 0)
                continue;
            var peak = peaks[index];
            if (harmonic == 1 || fundamental == 0)
            {
                peak.Residual = 0;
            }
            else
            {
                // Leave energy beyond what the lower note explains: octaves
                // and twelfths may genuinely share several spectral peaks.
                var predicted = fundamental * Math.Pow(harmonic, -decay);
                peak.Residual = Math.Max(0, peak.Residual - 1.16 * predicted);
            }
            peaks[index] = peak;
        }
    }

    private double EstimateDecay(PianoNote note, double fundamental)
    {
        if (fundamental <= 0)
            return 0.8;
        double numerator = 0, denominator = 0;
        var f0 = note.Frequency;
        for (var harmonic = 3; harmonic <= 9; harmonic += 2)
        {
            var frequency = f0 * harmonic;
            if (frequency >= MaxFrequency)
                break;
            var index = FindBestPeak(frequency, isFundamental: false, out _);
            if (index < 0)
                continue;
            var magnitude = peaks[index].Residual;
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

    private void FastFourierTransform()
    {
        for (var i = 1; i < FftSize; i++)
        {
            var j = bitReverse[i];
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }

        for (var length = 2; length <= FftSize; length <<= 1)
        {
            var half = length >> 1;
            var twiddleBase = half - 1;
            for (var start = 0; start < FftSize; start += length)
            {
                for (var offset = 0; offset < half; offset++)
                {
                    var even = start + offset;
                    var odd = even + half;
                    var cos = stageCos[twiddleBase + offset];
                    var sin = stageSin[twiddleBase + offset];
                    var oddReal = real[odd] * cos - imaginary[odd] * sin;
                    var oddImaginary = real[odd] * sin + imaginary[odd] * cos;
                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;
                }
            }
        }
    }
}