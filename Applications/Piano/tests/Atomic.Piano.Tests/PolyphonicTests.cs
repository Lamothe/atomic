using Xunit;

namespace Atomic.Piano.Tests;

public sealed class PolyphonicTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(45)]
    [InlineData(81)]
    public void FindsASingleNote(int midi)
    {
        var note = new PianoNote(midi);
        Assert.Equal([note], Detect(note));
    }

    [Fact]
    public void FindsSingleNotesAcrossMostOfKeyboardWithoutPhantomExtras()
    {
        var detector = new PolyphonicDetector();
        for (var midi = 36; midi <= 96; midi++) // C2 .. C7
        {
            var note = new PianoNote(midi);
            Assert.Equal([note], detector.Detect(Tone([note])));
        }
    }

    [Fact]
    public void RejectsSilence()
    {
        Assert.Empty(new PolyphonicDetector().Detect(new float[PolyphonicDetector.WindowSize]));
    }

    [Theory]
    [InlineData(0.01f)]
    [InlineData(0.1f)]
    [InlineData(0.5f)]
    public void RejectsWhiteNoise(float amplitude)
    {
        var detector = new PolyphonicDetector();
        var random = new Random(42);
        var samples = new float[PolyphonicDetector.WindowSize];
        for (var frame = 0; frame < 10; frame++)
        {
            for (var i = 0; i < samples.Length; i++)
                samples[i] = amplitude * (random.NextSingle() * 2 - 1);
            Assert.Empty(detector.Detect(samples));
        }
    }

    [Theory]
    [InlineData(0.02f)]
    [InlineData(0.2f)]
    public void RejectsPinkNoise(float amplitude)
    {
        var detector = new PolyphonicDetector();
        var random = new Random(7);
        var samples = new float[PolyphonicDetector.WindowSize];
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (var frame = 0; frame < 10; frame++)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var white = random.NextDouble() * 2 - 1;
                b0 = 0.99886 * b0 + white * 0.0555179;
                b1 = 0.99332 * b1 + white * 0.0750759;
                b2 = 0.96900 * b2 + white * 0.1538520;
                b3 = 0.86650 * b3 + white * 0.3104856;
                b4 = 0.55000 * b4 + white * 0.5329522;
                b5 = -0.7616 * b5 - white * 0.0168980;
                samples[i] = (float)(amplitude * (b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362) * 0.15);
                b6 = white * 0.115926;
            }
            Assert.Empty(detector.Detect(samples));
        }
    }

    [Fact]
    public void RejectsLowFrequencyRumble()
    {
        var detector = new PolyphonicDetector();
        var random = new Random(99);
        var samples = new float[PolyphonicDetector.WindowSize];
        double state = 0;
        for (var frame = 0; frame < 10; frame++)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                state = 0.995 * state + 0.05 * (random.NextDouble() * 2 - 1);
                samples[i] = (float)(0.4 * state);
            }
            Assert.Empty(detector.Detect(samples));
        }
    }

    [Fact]
    public void RejectsPercussiveThump()
    {
        var detector = new PolyphonicDetector();
        var random = new Random(123);
        var samples = new float[PolyphonicDetector.WindowSize];
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            samples[i] = (float)(0.6 * Math.Exp(-80 * time) * (random.NextDouble() * 2 - 1));
        }
        Assert.Empty(detector.Detect(samples));
    }

    [Theory]
    [InlineData("C4 E4 G4")]
    [InlineData("C4 G4")]
    [InlineData("A3 C4")]
    [InlineData("B3 D4")]
    [InlineData("C4 C5")]
    [InlineData("A3 A4")]
    [InlineData("C3 G4")]
    [InlineData("F3 A3 C4 F4")]
    [InlineData("E4 G4")]
    [InlineData("F4 A4")]
    [InlineData("D4 F4")]
    [InlineData("C4 E4")]
    public void FindsNotesSoundingTogether(string text)
    {
        Assert.True(Exercise.TryParse(text.Replace(' ', '+'), out var exercise, out _));
        var expected = exercise!.Steps[0];
        Assert.Equal(expected, Detect([.. expected]));
    }

    [Fact]
    public void HandlesDcOffsetOnSingleAndChordNotes()
    {
        var c4 = new PianoNote(60);
        var e4 = new PianoNote(64);
        var samples = Tone([c4, e4]);
        for (var i = 0; i < samples.Length; i++)
            samples[i] += 0.05f;
        Assert.Equal([c4, e4], new PolyphonicDetector().Detect(samples));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(57)]
    [InlineData(69)]
    public void SingleNoteWithStrongSecondHarmonicDoesNotHallucinateOctave(int midi)
    {
        var note = new PianoNote(midi);
        var samples = RealisticPianoTone([note], [0.45, 0.70, 0.35, 0.22, 0.14, 0.09, 0.05, 0.03], inharmonicity: 0.0003);
        Assert.Equal([note], new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void SingleNoteWithInharmonicityDoesNotHallucinateExtras()
    {
        var note = new PianoNote(60);
        var samples = RealisticPianoTone([note], [0.5, 0.35, 0.25, 0.18, 0.12, 0.08, 0.05, 0.03], inharmonicity: 0.0005);
        Assert.Equal([note], new PolyphonicDetector().Detect(samples));
    }

    [Theory]
    [InlineData("C4 E4 G4", 0.04f)]
    [InlineData("A3 C4", 0.04f)]
    [InlineData("C4", 0.05f)]
    [InlineData("C4 C5", 0.03f)]
    public void FindsNotesInBackgroundWhiteNoise(string text, float noiseAmplitude)
    {
        Assert.True(Exercise.TryParse(text.Replace(' ', '+'), out var exercise, out _));
        var expected = exercise!.Steps[0];
        var samples = Tone([.. expected]);
        var random = new Random(19);
        for (var i = 0; i < samples.Length; i++)
            samples[i] += noiseAmplitude * (random.NextSingle() * 2 - 1);
        Assert.Equal(expected, new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void FindsRealChordWithInharmonicityAndNoise()
    {
        var chord = new[] { new PianoNote(57), new PianoNote(60) }; // A3 + C4
        var samples = RealisticPianoTone(chord, [0.4, 0.32, 0.22, 0.16, 0.10, 0.07, 0.04, 0.02], inharmonicity: 0.0003);
        var random = new Random(31);
        for (var i = 0; i < samples.Length; i++)
            samples[i] += 0.03f * (random.NextSingle() * 2 - 1);
        Assert.Equal(chord, new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void FindsUnevenVolumeChord()
    {
        var c4 = new PianoNote(60);
        var g4 = new PianoNote(67);
        var samples = new float[PolyphonicDetector.WindowSize];
        AddTone(samples, c4, 1.0, [0.35, 0.25, 0.18, 0.13, 0.09, 0.06, 0.04, 0.02], 0.0002);
        AddTone(samples, g4, 0.45, [0.35, 0.25, 0.18, 0.13, 0.09, 0.06, 0.04, 0.02], 0.0002);
        Assert.Equal([c4, g4], new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void RejectsPureMainsHum()
    {
        var detector = new PolyphonicDetector();
        var samples = new float[PolyphonicDetector.WindowSize];
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            samples[i] = (float)(0.2 * Math.Sin(2 * Math.PI * 50 * time));
        }
        Assert.Empty(detector.Detect(samples));
    }

    [Fact]
    public void FindsRealChordInPinkNoise()
    {
        var chord = new[] { new PianoNote(64), new PianoNote(67) }; // E4 + G4
        var samples = RealisticPianoTone(chord, [0.35, 0.25, 0.18, 0.12, 0.08, 0.05, 0.03, 0.02], inharmonicity: 0.0002);
        var random = new Random(55);
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var white = random.NextDouble() * 2 - 1;
            b0 = 0.99886 * b0 + white * 0.0555179;
            b1 = 0.99332 * b1 + white * 0.0750759;
            b2 = 0.96900 * b2 + white * 0.1538520;
            b3 = 0.86650 * b3 + white * 0.3104856;
            b4 = 0.55000 * b4 + white * 0.5329522;
            b5 = -0.7616 * b5 - white * 0.0168980;
            samples[i] += (float)(0.05 * (b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362) * 0.15);
            b6 = white * 0.115926;
        }
        Assert.Equal(chord, new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void FindsOctaveChordWithRealisticHarmonics()
    {
        var chord = new[] { new PianoNote(60), new PianoNote(72) }; // C4 + C5
        var samples = RealisticPianoTone(chord, [0.40, 0.28, 0.18, 0.12, 0.08, 0.05, 0.03, 0.02], inharmonicity: 0.0002);
        Assert.Equal(chord, new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void FindsSemitoneClusterAndCloseThird()
    {
        var third = new[] { new PianoNote(60), new PianoNote(63) }; // C4 + Eb4
        Assert.Equal(third, Detect(third));
        var semitone = new[] { new PianoNote(60), new PianoNote(61) }; // C4 + C#4
        Assert.Equal(semitone, Detect(semitone));
    }

    [Fact]
    public void FindsSingleNoteWithStrongHammerNoiseAttack()
    {
        var c4 = new PianoNote(60);
        var samples = RealisticPianoTone([c4], [0.40, 0.30, 0.20, 0.14, 0.09, 0.06, 0.04, 0.02], inharmonicity: 0.0002);
        var random = new Random(88);
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            samples[i] += (float)(0.25 * Math.Exp(-70 * time) * (random.NextDouble() * 2 - 1));
        }
        Assert.Equal([c4], new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void FindsQuietNoteInRoomNoise()
    {
        var e4 = new PianoNote(64);
        var samples = new float[PolyphonicDetector.WindowSize];
        AddTone(samples, e4, 0.08, [0.40, 0.30, 0.20, 0.14, 0.09, 0.06, 0.04, 0.02], 0.0002);
        var random = new Random(91);
        for (var i = 0; i < samples.Length; i++)
            samples[i] += 0.01f * (random.NextSingle() * 2 - 1);
        Assert.Equal([e4], new PolyphonicDetector().Detect(samples));
    }

    [Fact]
    public void RejectsSubtleBackgroundHissAboveGate()
    {
        var detector = new PolyphonicDetector();
        var random = new Random(12);
        var samples = new float[PolyphonicDetector.WindowSize];
        // RMS ~0.01 (-40 dBFS), which is above the default -45 dBFS gate.
        for (var frame = 0; frame < 20; frame++)
        {
            for (var i = 0; i < samples.Length; i++)
                samples[i] = 0.017f * (random.NextSingle() * 2 - 1);
            Assert.Empty(detector.Detect(samples));
        }
    }

    [Fact]
    public void FindsEveryChopsticksChord()
    {
        var chopsticks = Exercise.Presets.Single(e => e.Name.StartsWith("Chopsticks", StringComparison.Ordinal));
        var detector = new PolyphonicDetector();
        foreach (var step in chopsticks.Steps.DistinctBy(Exercise.FormatStep))
        {
            var samples = RealisticPianoTone(step, [0.40, 0.30, 0.20, 0.14, 0.09, 0.06, 0.04, 0.02], inharmonicity: 0.0002);
            Assert.Equal(step, detector.Detect(samples));
        }
    }

    [Fact]
    public void CombinedDetectorPipelineRejectsNoiseAndTracksChopsticksOpening()
    {
        var monoDetector = new PitchDetector();
        var polyDetector = new PolyphonicDetector();
        var tracker = new PolyphonicNoteTracker();
        var window = new float[PolyphonicDetector.WindowSize];
        var hop = new float[PitchDetector.HopSize];
        var count = 0;
        var random = new Random(77);
        var onsets = new List<IReadOnlyList<PianoNote>>();
        const float gate = 0.0056f; // default sensitivity 7 (-45 dBFS)

        void PushHop(double startSample, IReadOnlyList<PianoNote> notes, double noteGain, float noiseAmp)
        {
            double mean = 0, power = 0;
            for (var i = 0; i < hop.Length; i++)
            {
                var sampleIndex = startSample + i;
                var time = sampleIndex / PitchDetector.SampleRate;
                double value = noiseAmp * (random.NextDouble() * 2 - 1);
                foreach (var note in notes)
                {
                    var env = noteGain * Math.Exp(-3.5 * time);
                    for (var h = 1; h <= 8; h++)
                    {
                        var freq = note.Frequency * h * Math.Sqrt(1 + 0.0002 * h * h);
                        value += env * (0.40 / Math.Pow(h, 0.75)) * Math.Sin(2 * Math.PI * freq * time + h * 0.5);
                    }
                }
                var s = (float)value;
                hop[i] = s;
                mean += s;
                power += s * s;
            }
            mean /= hop.Length;
            var level = (float)Math.Sqrt(Math.Max(0, power / hop.Length - mean * mean));
            Array.Copy(window, PitchDetector.HopSize, window, 0, window.Length - PitchDetector.HopSize);
            Array.Copy(hop, 0, window, window.Length - PitchDetector.HopSize, hop.Length);
            count = Math.Min(count + PitchDetector.HopSize, window.Length);

            PianoNote[] detected = [];
            if (level >= gate)
            {
                var mono = count >= PitchDetector.WindowSize
                    ? monoDetector.Detect(window.AsSpan(window.Length - PitchDetector.WindowSize))
                    : null;
                var several = count == window.Length ? polyDetector.Detect(window) : [];
                detected = several.Length > 1 || mono is null ? several : [mono.Value];
            }
            var frame = tracker.Update(detected, level);
            if (frame.NewNotes.Count > 0)
                onsets.Add(frame.NewNotes);
        }

        // 1 second of room noise above the default gate: zero false notes.
        for (var h = 0; h < 50; h++)
            PushHop(h * PitchDetector.HopSize, [], 0, 0.02f);
        Assert.Empty(onsets);

        // Play [A3+C4], pause, [A3+C4], pause, [E4+G4] in the same room noise.
        var a3c4 = new[] { new PianoNote(57), new PianoNote(60) };
        var e4g4 = new[] { new PianoNote(64), new PianoNote(67) };
        foreach (var step in new[] { a3c4, a3c4, e4g4 })
        {
            for (var h = 0; h < 25; h++)
                PushHop(h * PitchDetector.HopSize, step, 0.5, 0.02f);
            for (var h = 0; h < 15; h++)
                PushHop(h * PitchDetector.HopSize, [], 0, 0.02f);
        }
        Assert.Equal([a3c4, a3c4, e4g4], onsets);
    }

    private static PianoNote[] Detect(params PianoNote[] notes) =>
        new PolyphonicDetector().Detect(Tone(notes));

    // A piano-like tone: decaying harmonics, each with its own phase.
    private static float[] Tone(IReadOnlyList<PianoNote> notes) =>
        RealisticPianoTone(notes, [0.30, 0.30 / Math.Pow(2, 0.7), 0.30 / Math.Pow(3, 0.7), 0.30 / Math.Pow(4, 0.7),
            0.30 / Math.Pow(5, 0.7), 0.30 / Math.Pow(6, 0.7), 0.30 / Math.Pow(7, 0.7), 0.30 / Math.Pow(8, 0.7)], 0);

    private static float[] RealisticPianoTone(IReadOnlyList<PianoNote> notes, double[] harmonics, double inharmonicity)
    {
        var samples = new float[PolyphonicDetector.WindowSize];
        foreach (var note in notes)
            AddTone(samples, note, 1.0, harmonics, inharmonicity);
        return samples;
    }

    private static void AddTone(float[] samples, PianoNote note, double gain, double[] harmonics, double inharmonicity)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            double time = (double)i / PitchDetector.SampleRate;
            var envelope = gain * Math.Exp(-3 * time);
            double value = 0;
            for (var harmonic = 1; harmonic <= harmonics.Length; harmonic++)
            {
                var frequency = note.Frequency * harmonic * Math.Sqrt(1 + inharmonicity * harmonic * harmonic);
                var phase = harmonic * 0.7 + note.Midi * 0.13;
                value += harmonics[harmonic - 1] * envelope * Math.Sin(2 * Math.PI * frequency * time + phase);
            }
            samples[i] += (float)value;
        }
    }
}