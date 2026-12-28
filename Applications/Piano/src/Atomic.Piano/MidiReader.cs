using System.Buffers.Binary;

namespace Atomic.Piano;

internal readonly record struct MidiStrike(long Start, long End, byte Key, byte Channel, byte Program, PianoHand Hand = PianoHand.Unknown, byte Velocity = 80);
internal sealed record MidiTrack(string Name, IReadOnlyList<MidiStrike> Notes);
internal readonly record struct MidiTempo(long Tick, int MicrosecondsPerQuarter);
internal sealed record MidiDocument(IReadOnlyList<MidiTrack> Tracks, MidiClock Clock, MidiMetadata? Metadata = null,
    IReadOnlyList<MidiTimeSignature>? TimeSignatures = null);

/// <summary>Reads Standard MIDI Files, independently of GTK and the current lesson.</summary>
internal static class MidiReader
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const int MaxTracks = 256;
    private const int MaxEvents = 500_000;

    public static async Task<MidiDocument> OpenAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > MaxBytes)
            throw new InvalidDataException("Choose a MIDI file no larger than 16 MiB.");
        var data = new byte[(int)file.Length];
        await file.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return Read(data, token);
    }

    public static MidiDocument Read(ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        var file = new Reader(data);
        if (data.Length < 4 || !file.Take(4).SequenceEqual("MThd"u8))
            throw new InvalidDataException("This is not a Standard MIDI File (.mid or .midi).");
        var header = new Reader(file.Chunk());
        var format = header.UInt16();
        if (format > 1)
            throw new InvalidDataException("Only MIDI format 0 and format 1 are supported. Export format 2 files as format 1 first.");
        var trackCount = header.UInt16();
        if (trackCount is 0 or > MaxTracks || (format == 0 && trackCount != 1))
            throw new InvalidDataException("This MIDI file has an invalid or unsupported number of tracks.");
        var division = header.UInt16();
        var tracks = new List<MidiTrack>(trackCount);
        var tempos = new List<MidiTempo>();
        var signatures = new List<MidiTimeSignature>();
        var metadata = new MidiMetadataReader();
        var budget = MaxEvents;
        while (tracks.Count < trackCount)
        {
            token.ThrowIfCancellationRequested();
            var kind = file.Take(4);
            var track = file.Chunk();
            if (kind.SequenceEqual("MTrk"u8))
                tracks.Add(ReadTrack(track, tempos, signatures, metadata, ref budget, token));
        }
        return new(tracks, new MidiClock(division, tempos), metadata.Build(tracks[0].Name), signatures);
    }

    private static MidiTrack ReadTrack(ReadOnlySpan<byte> data, List<MidiTempo> tempos, List<MidiTimeSignature> signatures,
        MidiMetadataReader metadata, ref int budget, CancellationToken token)
    {
        var track = new Reader(data);
        var notes = new List<MidiStrike>();
        var down = new Queue<int>?[16 * 128];
        var programs = new byte[16];
        var name = "";
        long tick = 0;
        byte running = 0;
        while (!track.AtEnd)
        {
            if (--budget < 0)
                throw new InvalidDataException("This MIDI file has too many events to import.");
            if ((budget & 1023) == 0)
                token.ThrowIfCancellationRequested();
            tick += track.VariableLength();
            var next = track.Byte();
            if (next == 0xff)
            {
                running = 0;
                var type = track.Byte();
                var payload = track.Take(track.VariableLength());
                if (type == 0x2f) // End of track; ignore any padding in the chunk.
                    break;
                if (type == 0x03 && name.Length == 0)
                    name = MidiMetadataReader.SingleLine(MidiMetadataReader.Decode(payload, 240));
                if (type is 0x01 or 0x02)
                    metadata.Add(type, payload);
                if (type == 0x51 && payload.Length == 3)
                {
                    var tempo = (payload[0] << 16) | (payload[1] << 8) | payload[2];
                    if (tempo > 0)
                        tempos.Add(new(tick, tempo));
                }
                if (type == 0x58 && payload.Length == 4 && payload[0] > 0 && payload[1] <= 8)
                    signatures.Add(new(tick, payload[0], payload[1]));
                continue;
            }
            if (next is 0xf0 or 0xf7)
            {
                running = 0;
                track.Take(track.VariableLength());
                continue;
            }

            byte first;
            if (next >= 0x80)
            {
                if (next >= 0xf0)
                    throw new InvalidDataException("This MIDI track contains an unsupported status byte.");
                running = next;
                first = track.DataByte();
            }
            else
            {
                if (running == 0)
                    throw new InvalidDataException("This MIDI track contains a note with no event status.");
                first = next;
            }

            var channel = (byte)(running & 0xf);
            var command = running >> 4;
            var second = command is 0xc or 0xd ? (byte)0 : track.DataByte();
            if (command == 0xc)
            {
                programs[channel] = first;
            }
            else if (command is 0x8 or 0x9)
            {
                var key = channel * 128 + first;
                if (command == 0x9 && second != 0)
                {
                    (down[key] ??= new Queue<int>()).Enqueue(notes.Count);
                    notes.Add(new(tick, -1, first, channel, programs[channel], Velocity: second));
                }
                else if (down[key] is { } presses && presses.TryDequeue(out var index))
                {
                    notes[index] = notes[index] with { End = tick };
                }
            }
        }

        // Some sequencers omit note-offs at the end. Keep the attack and end the bar at the track boundary.
        foreach (var presses in down)
        {
            if (presses is null)
                continue;
            foreach (var index in presses)
                notes[index] = notes[index] with { End = tick };
        }
        return new(name, notes);
    }

    private ref struct Reader(ReadOnlySpan<byte> remaining)
    {
        private ReadOnlySpan<byte> remaining = remaining;
        public bool AtEnd => remaining.IsEmpty;

        public ReadOnlySpan<byte> Take(int count)
        {
            if ((uint)count > remaining.Length)
                throw new InvalidDataException("The MIDI file ended inside a header or event.");
            var result = remaining[..count];
            remaining = remaining[count..];
            return result;
        }

        public byte Byte() => Take(1)[0];
        public ushort UInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public ReadOnlySpan<byte> Chunk() => Take(BinaryPrimitives.ReadInt32BigEndian(Take(4)));

        public byte DataByte()
        {
            var value = Byte();
            return value < 0x80 ? value : throw new InvalidDataException("This MIDI track contains an invalid data byte.");
        }

        public int VariableLength()
        {
            var value = 0;
            for (var i = 0; i < 4; i++)
            {
                var next = Byte();
                value = (value << 7) | (next & 0x7f);
                if (next < 0x80)
                    return value;
            }
            throw new InvalidDataException("This MIDI file contains an invalid event length or time.");
        }
    }
}

internal sealed class MidiClock
{
    private readonly record struct Segment(long Tick, double Seconds, double SecondsPerTick);
    private readonly Segment[] segments;
    public int TicksPerQuarter { get; }

    public MidiClock(ushort division, IEnumerable<MidiTempo> tempos)
    {
        if ((division & 0x8000) != 0)
        {
            var ticksPerFrame = division & 0xff;
            var frames = -(sbyte)(division >> 8);
            if (ticksPerFrame == 0 || frames is not (24 or 25 or 29 or 30))
                throw new InvalidDataException("The MIDI file has an invalid SMPTE time division.");
            segments = [new(0, 0, 1.0 / (ticksPerFrame * (frames == 29 ? 30_000.0 / 1001 : frames)))];
            return;
        }
        if (division == 0)
            throw new InvalidDataException("The MIDI file has an invalid time division.");

        TicksPerQuarter = division;
        var points = new List<Segment> { new(0, 0, 0.5 / division) }; // 120 BPM default.
        foreach (var tempo in tempos.OrderBy(t => t.Tick))
        {
            var last = points[^1];
            var point = new Segment(tempo.Tick, At(last, tempo.Tick), tempo.MicrosecondsPerQuarter / (1_000_000.0 * division));
            if (last.Tick == point.Tick)
                points[^1] = point;
            else
                points.Add(point);
        }
        segments = [.. points];
    }

    public double Seconds(double tick)
    {
        int lo = 0, hi = segments.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (segments[mid].Tick <= tick)
                lo = mid;
            else
                hi = mid;
        }
        return At(segments[lo], tick);
    }

    private static double At(Segment segment, double tick) =>
        segment.Seconds + (tick - segment.Tick) * segment.SecondsPerTick;
}
