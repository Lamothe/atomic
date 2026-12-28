using System.Buffers.Binary;
using Xunit;

namespace Atomic.Piano.Tests;

public sealed class MidiTests
{
    [Fact]
    public void ReadsRunningStatusNoteOnZeroAndRealNoteOffs()
    {
        var file = MidiReader.Read(Smf(0, 480, Track(
            "00 90 3C 40 00 40 30 83 60 3C 00 00 80 40 20 00 FF 2F 00")));
        var track = Assert.Single(file.Tracks);
        Assert.Equal([new MidiStrike(0, 480, 60, 0, 0, Velocity: 64), new MidiStrike(0, 480, 64, 0, 0, Velocity: 48)], track.Notes);
        var part = Assert.Single(MidiPart.Choices(file));
        var step = Assert.Single(MidiPractice.Build(part, file.Clock).Steps);
        Assert.Equal([new PianoNote(60), new PianoNote(64)], step.Keys);
        Assert.Equal([0.5, 0.5], step.Lengths);
        Assert.Equal([64, 48], step.Velocities.Select(v => (int)v));
    }

    [Fact]
    public void CombinesPianoPartsKeepsIndividualChannelsAndExcludesDrums()
    {
        var file = MidiReader.Read(Smf(1, 480,
            Track("00 FF 51 03 07 A1 20 00 FF 2F 00"),
            Track("00 FF 03 04 4C 65 66 74 00 90 30 40 83 60 80 30 00 00 FF 2F 00"),
            Track("00 FF 03 05 52 69 67 68 74 00 C1 04 00 91 3C 40 00 C2 28 00 92 48 40 00 99 28 50 81 70 FF 2F 00")));
        var choices = MidiPart.Choices(file);
        Assert.Equal(["All piano parts", "All melodic parts", "Track 2 · Channel 1 — Left", "Track 3 · Channel 2 — Right", "Track 3 · Channel 3 — Right"],
            choices.Select(choice => choice.Label));
        var piano = Assert.Single(MidiPractice.Build(choices[0], file.Clock).Steps);
        Assert.Equal([new PianoNote(48), new PianoNote(60)], piano.Keys);
        Assert.Equal([0.5, 0.25], piano.Lengths);
        var all = Assert.Single(MidiPractice.Build(choices[1], file.Clock).Steps);
        Assert.Equal([new PianoNote(48), new PianoNote(60), new PianoNote(72)], all.Keys);
    }

    [Fact]
    public void GroupsCloseStrikesWithoutMergingRepeatsOrDroppingWideChords()
    {
        var clock = new MidiClock(500, []);
        var notes = new MidiStrike[] {
            new(0, 160, 16, 0, 0), new(0, 160, 55, 0, 0), new(0, 160, 60, 0, 0),
            new(0, 50, 60, 1, 0), new(5, 165, 64, 0, 0), new(14, 174, 67, 0, 0), new(29, 170, 72, 0, 0),
            new(30, 80, 60, 0, 0), new(64, 150, 62, 0, 0)
        };
        var practice = MidiPractice.Build(new("keys", notes), clock);
        Assert.Equal(1, practice.Skipped);
        Assert.Equal(3, practice.Steps.Count);
        Assert.Equal([55, 60, 64, 67, 72], practice.Steps[0].Keys.Select(n => n.Midi));
        Assert.Equal(0.16, practice.Steps[0].Lengths[1], precision: 6);
        Assert.Equal(60, Assert.Single(practice.Steps[1].Keys).Midi);
        Assert.Equal(62, Assert.Single(practice.Steps[2].Keys).Midi);
        var exercise = practice.ExerciseFor("section", 2, 3);
        Assert.Equal(2, exercise.Steps.Count);
        var run = new Practice(exercise);
        Assert.True(run.Play([new(60)])!.Correct);
        Assert.True(run.Play([new(62)])!.Correct);
        Assert.Null(run.ExpectedStep);
    }

    [Fact]
    public void PreservesTempoChangesAndRelativeBarLengthsInSelectedSection()
    {
        var file = MidiReader.Read(Smf(1, 480,
            Track("00 FF 51 03 07 A1 20 83 60 FF 51 03 0F 42 40 00 FF 2F 00"),
            Track("00 90 3C 40 81 70 80 3C 00 81 70 90 3E 40 81 70 80 3E 00 81 70 90 40 40 83 60 80 40 00 00 FF 2F 00")));
        var sequence = MidiPractice.Build(Assert.Single(MidiPart.Choices(file)), file.Clock);
        Assert.Equal([0, 0.5, 1.5], sequence.Steps.Select(s => s.Seconds));
        Assert.Equal([0.25, 0.5, 1], sequence.Steps.Select(s => Assert.Single(s.Lengths)));
        var whole = sequence.ExerciseFor("whole", 1, 3).Roll!;
        Assert.True(whole.Positions[2] - whole.Positions[1] > whole.Positions[1]);
        var section = sequence.ExerciseFor("section", 2, 3).Roll!;
        Assert.Equal(0, section.Positions[0]);
        Assert.Equal(section.Positions[1] / 2, section.Position(0.5));
        Assert.True(section.Lengths[1][0] > section.Lengths[0][0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.ExerciseFor("bad", 2, 1));
    }

    [Fact]
    public void ReadsTimeSignaturesFromTheConductorTrackAndIgnoresMalformedOnes()
    {
        var file = MidiReader.Read(Smf(1, 480,
            Track("00 FF 58 04 09 03 18 08 00 FF 58 04 00 02 18 08 90 70 FF 58 04 03 02 18 08 00 FF 2F 00"),
            Track("00 90 3C 40 83 60 80 3C 00 00 FF 2F 00")));
        Assert.Equal([new(0, 9, 3), new(2160, 3, 2)], file.TimeSignatures);
    }

    [Fact]
    public void SupportsSmpteTimeAndSkipsOtherEventTypes()
    {
        var file = MidiReader.Read(Smf(0, 0xe728, Track( // 25 frames/s, 40 ticks/frame
            "00 F0 03 01 02 F7 00 D0 01 00 E0 00 40 00 B0 40 7F 00 90 45 40 87 68 80 45 00 00 FF 2F 00")));
        var note = Assert.Single(Assert.Single(file.Tracks).Notes);
        Assert.Equal(1.0, file.Clock.Seconds(note.End), precision: 6);
    }

    [Fact]
    public void ImportsBeyondTheCustomExerciseLimit()
    {
        var notes = Enumerable.Range(0, 600).Select(i => new MidiStrike(i * 60L, i * 60L + 60, 60, 0, 0)).ToArray();
        var full = MidiPractice.Build(new("long part", notes), new MidiClock(480, [])).ExerciseFor("long", 1, 600);
        Assert.Equal(600, full.Steps.Count);
    }

    [Theory]
    [InlineData("00 3C 40")]
    [InlineData("80 80 80 80 00 90 3C 40")]
    [InlineData("00 90 3C")]
    [InlineData("00 90 FF 40")]
    [InlineData("00 FF 03 7F 61")]
    [InlineData("00 F4")]
    public void RejectsMalformedEvents(string events) =>
        Assert.Throws<InvalidDataException>(() => MidiReader.Read(Smf(0, 480, Track(events))));

    [Fact]
    public void RejectsTruncatedWrongTypeAndUnsupportedFormat()
    {
        var valid = Smf(0, 480, Track("00 FF 2F 00"));
        Assert.Throws<InvalidDataException>(() => MidiReader.Read(valid.AsSpan()[..^1]));
        Assert.Throws<InvalidDataException>(() => MidiReader.Read("not midi"u8));
        Assert.Throws<InvalidDataException>(() => MidiReader.Read(Smf(2, 480, Track("00 FF 2F 00"))));
        Assert.Throws<InvalidDataException>(() => MidiReader.Read(Smf(0, 0, Track("00 FF 2F 00"))));
    }

    [Fact]
    public void HandlesNoPlayableNotes()
    {
        var file = MidiReader.Read(Smf(0, 480, Track("00 99 3C 40 00 90 10 40 00 FF 2F 00")));
        Assert.Empty(MidiPart.Choices(file));
    }

    [Fact]
    public void ReadsUtf8MidiTextAndKeepsTrackNamesIndependentOfSongTitle()
    {
        var midi = MidiReader.Read(Smf(1, 480,
            [.. Meta(0x01, "Title: Étude in A"), .. Meta(0x01, "Composer: Frédéric Test"),
                .. Meta(0x01, "Notes: Practise hands separately."), .. Meta(0x01, "Source: https://example.org/piano/test/"),
                .. Meta(0x02, "Example credit"), .. Meta(0x03, "catalogue-slug"), .. Track("00 FF 2F 00")],
            [.. Meta(0x03, "Main droite"), .. Track("00 90 3C 40 83 60 80 3C 00 00 FF 2F 00")],
            [.. Meta(0x03, "Main gauche"), .. Track("00 91 30 40 83 60 81 30 00 00 FF 2F 00")]));
        var song = MidiSong.Open(midi);
        Assert.Equal("Étude in A", song.Exercise.Name);
        Assert.Equal("Frédéric Test", song.Metadata.Composer);
        Assert.Equal("https://example.org/piano/test/", song.Metadata.Source?.AbsoluteUri);
        Assert.Equal("Example credit", song.Metadata.Copyright);
        Assert.Equal("catalogue-slug", midi.Tracks[0].Name);
        Assert.Equal([PianoHand.Left, PianoHand.Right], Assert.Single(song.Exercise.MidiSteps!).Hands);
    }

    [Fact]
    public void UsesSequenceNameOrUntitledWithoutGuessingComposer()
    {
        var note = Track("00 90 3C 40 83 60 80 3C 00 00 FF 2F 00");
        var named = MidiReader.Read(Smf(0, 480, [.. Meta(0x03, "An example"), .. note]));
        Assert.Equal("An example", MidiSong.Open(named).Exercise.Name);
        var unnamed = MidiReader.Read(Smf(0, 480, [.. Meta(0x03, "Main droite"), .. Meta(0x01, "Source: file:///tmp/test"), .. note]));
        var fallback = MidiSong.Open(unnamed);
        Assert.Equal("Untitled song", fallback.Exercise.Name);
        Assert.Null(fallback.Metadata.Composer);
        Assert.Null(fallback.Metadata.Source);
    }

    [Fact]
    public async Task LibraryReadsTitlesAndComposersWithoutExposingFilenames()
    {
        var folder = Directory.CreateTempSubdirectory("atomic-piano-library-");
        try
        {
            var playable = Track("00 90 3C 40 83 60 80 3C 00 00 FF 2F 00");
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "slug-with-no-credit.MID"), Smf(0, 480, playable), CancellationToken.None);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "song-124.midi"), Smf(0, 480,
                [.. Meta(0x01, "Title: Étude"), .. Meta(0x01, "Composer: Frédéric Test"), .. playable]), CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "invalid.mid"), "not a song", CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "ignore.txt"), "not a song", CancellationToken.None);
            var library = await SongLibrary.ScanAsync(folder.FullName, CancellationToken.None);
            Assert.Equal(["Étude", "Untitled song"], library.Songs.Select(song => song.Title));
            Assert.Equal(1, library.Skipped);
            var entry = Assert.Single(library.Songs, song => song.Matches("etude frederic"));
            Assert.Equal("Frédéric Test", entry.Credit);
            Assert.DoesNotContain(library.Songs, song => song.Matches("slug-with-no-credit"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static byte[] Meta(byte type, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        Assert.True(bytes.Length < 128);
        return [0, 0xff, type, (byte)bytes.Length, .. bytes];
    }

    private static byte[] Track(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    private static byte[] Smf(ushort format, ushort division, params byte[][] tracks)
    {
        using var stream = new MemoryStream();
        stream.Write("MThd\0\0\0\u0006"u8);
        Span<byte> field = stackalloc byte[4];
        foreach (var value in new[] { format, (ushort)tracks.Length, division })
        {
            BinaryPrimitives.WriteUInt16BigEndian(field, value);
            stream.Write(field[..2]);
        }
        foreach (var track in tracks)
        {
            stream.Write("MTrk"u8);
            BinaryPrimitives.WriteInt32BigEndian(field, track.Length);
            stream.Write(field);
            stream.Write(track);
        }
        return stream.ToArray();
    }
}
