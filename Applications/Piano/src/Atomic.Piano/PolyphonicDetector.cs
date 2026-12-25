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
    public const int MaxNotes = 4;

    private const int FftSize = WindowSize * 2;
    private const int HalfFft = FftSize / 2;
    private const double BinWidth = (double)PitchDetector.SampleRate / FftSize;
    private const double MinFrequency = 25.0;
    private const double MaxFrequency = 6_500.0;
    private const int MinBin = (int)(MinFrequency / BinWidth);
    private const int MaxBin = (int)(MaxFrequency / BinWidth);
    private const int FloorHalfWidth = 40;
    private const int FloorGuard = 6;
    private const int MaxHarmonic = 8;
    private const int MaxPeelHarmonic = 12;
    private const double MinRms = 1e-4;
    private const double PeakToFloorRatio = 4.5;
    private const double MinPeakRelativeToMax = 0.03;
    private const double MinTonalEnergyRatio = 0.08;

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

    private struct Peak(double frequency, double magnitude, double power)
    {
        public readonly double Frequency = frequency;
        public readonly double Magnitude = magnitude;
        public readonly double Power = power;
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
        double firstScore = 0, firstFundamental = 0;
        var initialPeakPower = PeakResidualPower();

        for (var iteration = 0; iteration < MaxNotes; iteration++)
        {
            if (iteration > 0 && PeakResidualPower() < 0.06 * initialPeakPower)
                break;

            var bestMidi = -1;
            double bestScore = 0, bestFundamental = 0;
            var bestIsHarmonicOfPicked = false;

            for (var midi = PianoNote.Lowest; midi <= PianoNote.Highest; midi++)
            {
                if (pickedMask[midi])
                    continue;
                var note = new PianoNote(midi);
                var f0 = note.Frequency;
                var fundamentalIndex = FindBestPeak(f0, isFundamental: true, out var fundamentalWeight);
                if (fundamentalIndex < 0)
                    continue;

                var fundamental = peaks[fundamentalIndex].Residual;
                var minFundamentalRatio = midi < 48 ? 0.025 : 0.04;
                if (fundamental < minFundamentalRatio * globalMax)
                    continue;

                var isHarmonicOfPicked = iteration > 0 && IsHarmonicOfPicked(f0, notes);

                double score = 0, weights = 0, strongest = fundamental;
                double oddUpper = 0, evenEnergy = 0;
                var available = 0;
                var matched = 0;
                var matchedUpperOwn = 0;

                for (var harmonic = 1; harmonic <= MaxHarmonic; harmonic++)
                {
                    var frequency = f0 * harmonic;
                    if (frequency >= MaxFrequency)
                        break;
                    available++;
                    var weight = 1.0 / Math.Sqrt(harmonic);
                    weights += weight;

                    var index = harmonic == 1 ? fundamentalIndex : FindBestPeak(frequency, isFundamental: false, out _);
                    if (index < 0)
                        continue;
                    var mag = peaks[index].Residual;
                    if (mag <= 0)
                        continue;

                    if (mag > strongest)
                        strongest = mag;
                    if (mag >= 0.05 * globalMax)
                        matched++;
                    if (harmonic >= 2 && mag >= 0.18 * fundamental)
                        matchedUpperOwn++;
                    if (harmonic >= 3 && (harmonic & 1) == 1)
                        oddUpper += mag;
                    else if ((harmonic & 1) == 0)
                        evenEnergy += mag;

                    score += weight * mag;
                }

                if (weights <= 0)
                    continue;
                score /= weights;

                // Apply gentle tuning fit so a peak near the edge of the
                // tolerance window does not beat a centred candidate.
                score *= 0.8 + 0.2 * fundamentalWeight;

                // A candidate whose fundamental is dwarfed by its harmonics is
                // usually a sub-octave or sub-fifth ghost of a higher note.
                var prominence = strongest > 0 ? fundamental / strongest : 0;
                if (prominence < 0.18)
                    continue;
                if (prominence < 0.40)
                    score *= prominence / 0.40;

                // Sub-octave check: a lone C4 excites C3's even harmonics
                // (2, 4, 6, 8) but leaves C3's fundamental and odd harmonics empty.
                if (available >= 4 && evenEnergy > 0 && fundamental < 0.35 * evenEnergy && oddUpper < 0.22 * evenEnergy)
                    continue;

                // Require harmonic corroboration for notes that have several
                // harmonics below the analysis ceiling, killing stray spikes.
                if (available >= 3 && matched < 2)
                    continue;
                if (matched < 2 && fundamental < 0.35 * globalMax)
                    continue;

                // An upper octave/twelfth of an already-picked note must leave
                // its own coherent harmonic footprint across multiple upper
                // partials, rather than a lone leftover bump at 2f.
                if (isHarmonicOfPicked)
                {
                    var requiredUpper = available >= 4 ? 2 : available >= 2 ? 1 : 0;
                    if (matchedUpperOwn < requiredUpper)
                        continue;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMidi = midi;
                    bestFundamental = fundamental;
                    bestIsHarmonicOfPicked = isHarmonicOfPicked;
                }
            }

            if (bestMidi < 0)
                break;

            if (iteration == 0)
            {
                if (bestScore < 0.15 * globalMax || bestFundamental < 0.12 * globalMax)
                    break;
                firstScore = bestScore;
                firstFundamental = bestFundamental;
            }
            else
            {
                var minScoreRatio = bestIsHarmonicOfPicked ? 0.30 : 0.22;
                var minFundamentalRatio = bestIsHarmonicOfPicked ? 0.18 : 0.12;
                if (bestScore < minScoreRatio * firstScore || bestFundamental < minFundamentalRatio * firstFundamental)
                    break;
            }

            var picked = new PianoNote(bestMidi);
            pickedMask[bestMidi] = true;
            notes.Add(picked);
            SubtractHarmonics(picked, bestFundamental);
        }

        notes.Sort((a, b) => a.Midi.CompareTo(b.Midi));
        return [.. notes];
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
            if (floor > 0 && centre < PeakToFloorRatio * floor)
                continue;

            // Parabolic interpolation on log magnitude for sub-bin accuracy.
            var alpha = Math.Log(Math.Max(magnitude[bin - 1], 1e-12));
            var beta = Math.Log(Math.Max(centre, 1e-12));
            var gamma = Math.Log(Math.Max(magnitude[bin + 1], 1e-12));
            var denominator = alpha - 2 * beta + gamma;
            var shift = denominator < 0 ? Math.Clamp(0.5 * (alpha - gamma) / denominator, -0.5, 0.5) : 0;
            var frequency = (bin + shift) * BinWidth;

            var peakPower = 0.0;
            var start = Math.Max(MinBin, bin - 2);
            var end = Math.Min(MaxBin, bin + 2);
            for (var b = Math.Max(start, lastCountedBin + 1); b <= end; b++)
                peakPower += magnitude[b] * magnitude[b];
            lastCountedBin = Math.Max(lastCountedBin, end);
            tonalPower += peakPower;

            peaks.Add(new Peak(frequency, centre, centre * centre));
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

    private int FindBestPeak(double targetFrequency, bool isFundamental, out double bestWeight)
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
            if (residual <= 0)
                continue;
            var diff = Math.Abs(peaks[i].Frequency - targetFrequency);
            if (diff > tolerance)
            {
                if (peaks[i].Frequency > targetFrequency + tolerance)
                    break;
                continue;
            }
            var weight = Math.Exp(-0.5 * (diff / sigma) * (diff / sigma));
            var score = residual * weight;
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
                bestWeight = weight;
            }
        }
        return bestIndex;
    }

    private double PeakResidualPower()
    {
        double total = 0;
        for (var i = 0; i < peaks.Count; i++)
        {
            var r = peaks[i].Residual;
            total += r * r;
        }
        return total;
    }

    private static bool IsHarmonicOfPicked(double frequency, List<PianoNote> picked)
    {
        foreach (var note in picked)
        {
            var ratio = frequency / note.Frequency;
            if (ratio < 1.9)
                continue;
            var nearest = Math.Round(ratio);
            if (nearest is >= 2 and <= 6 && Math.Abs(ratio - nearest) / nearest < 0.025)
                return true;
        }
        return false;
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
            if (harmonic == 1)
            {
                peak.Residual = 0;
            }
            else
            {
                var predicted = fundamental * Math.Pow(harmonic, -decay);
                peak.Residual = Math.Max(0, peak.Residual - predicted * 0.95);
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