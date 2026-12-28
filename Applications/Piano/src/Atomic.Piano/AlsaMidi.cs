using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Atomic.Piano;

/// <summary>Subscribes to an ALSA sequencer source; it does not open the microphone or echo MIDI.</summary>
internal sealed class AlsaMidi : IDisposable
{
    private const string Library = "libasound.so.2";
    private const int Input = 2;
    private const int NonBlocking = 1;
    private const int TryAgain = -11; // EAGAIN on Linux.
    private const uint CanRead = (1 << 0) | (1 << 5);
    private const uint CanReceive = (1 << 1) | (1 << 6);
    private const uint GenericMidi = 1 << 1;
    private const uint Hardware = 1 << 16;
    private const uint Application = 1 << 20;

    private readonly nint sequencer;
    private readonly nint decoder;
    private readonly nint portInfo;
    private readonly int client;
    private readonly int port;
    public string Name { get; }

    private AlsaMidi(nint sequencer, nint decoder, nint portInfo, int client, int port, string name)
    {
        this.sequencer = sequencer;
        this.decoder = decoder;
        this.portInfo = portInfo;
        this.client = client;
        this.port = port;
        Name = name;
    }

    public static AlsaMidi? TryOpen()
    {
        nint seq = 0, clientInfo = 0, portInfo = 0, decoder = 0;
        try
        {
            if (snd_seq_open(out seq, "default", Input, NonBlocking) < 0 ||
                snd_seq_client_info_malloc(out clientInfo) < 0 || snd_seq_port_info_malloc(out portInfo) < 0)
                return null;

            var destination = snd_seq_create_simple_port(seq, "Piano input", CanReceive, GenericMidi | Application);
            if (destination < 0)
                return null;
            snd_seq_set_client_name(seq, "ATOMIC Piano");
            snd_seq_client_info_set_client(clientInfo, -1);
            var foundHardware = false;
            while (snd_seq_query_next_client(seq, clientInfo) >= 0)
            {
                var client = snd_seq_client_info_get_client(clientInfo);
                if (client is 0 or 14) // System and MIDI Through are not piano devices.
                    continue;
                snd_seq_port_info_set_client(portInfo, client);
                snd_seq_port_info_set_port(portInfo, -1);
                while (snd_seq_query_next_port(seq, portInfo) >= 0)
                {
                    const uint required = Hardware | GenericMidi;
                    if ((snd_seq_port_info_get_type(portInfo) & required) != required ||
                        (snd_seq_port_info_get_capability(portInfo) & CanRead) != CanRead)
                        continue;
                    foundHardware = true;
                    var port = snd_seq_port_info_get_port(portInfo);
                    if (snd_seq_connect_from(seq, destination, client, port) < 0)
                        continue;
                    if (snd_midi_event_new(32, out decoder) < 0)
                        throw new IOException("Could not open the connected piano. Try listening again.");
                    snd_midi_event_no_status(decoder, 1);
                    var name = Marshal.PtrToStringUTF8(snd_seq_client_info_get_name(clientInfo)) ?? "USB piano";
                    var result = new AlsaMidi(seq, decoder, portInfo, client, port, name);
                    seq = decoder = portInfo = 0; // Ownership moved to the connected reader.
                    return result;
                }
            }
            if (foundHardware)
                throw new IOException("Could not connect to the piano. Check that it is still available and try again.");
            return null;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally
        {
            if (decoder != 0) snd_midi_event_free(decoder);
            if (portInfo != 0) snd_seq_port_info_free(portInfo);
            if (clientInfo != 0) snd_seq_client_info_free(clientInfo);
            if (seq != 0) snd_seq_close(seq);
        }
    }

    public async Task ListenAsync(IProgress<AudioFrame> frames, InputSeekGate seek, CancellationToken token)
    {
        var epoch = seek.Epoch;
        var tracker = new MidiKeyTracker(frame => frames.Report(frame with { InputEpoch = epoch }));
        var start = Stopwatch.GetTimestamp();
        double checkDeviceAt = 0;
        var bytes = new byte[32];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var now = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (now >= checkDeviceAt)
            {
                if (snd_seq_get_any_port_info(sequencer, client, port, portInfo) < 0)
                    throw new IOException("The connected piano disconnected. Reconnect it and start listening again.");
                checkDeviceAt = now + 500;
            }
            var nextEpoch = seek.Epoch;
            var crossedBoundary = epoch != nextEpoch;
            if (crossedBoundary)
            {
                tracker.DiscardAttempt();
                epoch = nextEpoch;
            }
            // Still track releases and held keys, but do not judge queued input across a seek.
            var acceptsAttacks = !crossedBoundary && InputSeekGate.IsListening(epoch);
            // Bound each drain so cancellation and disconnect checks cannot starve.
            for (var i = 0; i < 128; i++)
            {
                var read = snd_seq_event_input(sequencer, out var midiEvent);
                if (read == TryAgain)
                    break;
                if (read < 0)
                    throw new IOException("Could not read notes from the connected piano. Try listening again.");
                // The first byte of snd_seq_event_t is its event type: note-on, note-off or controller.
                if (midiEvent != 0 && Marshal.ReadByte(midiEvent) is 6 or 7 or 10 &&
                    snd_midi_event_decode(decoder, bytes, bytes.Length, midiEvent) == 3)
                    tracker.Push(bytes.AsSpan(0, 3), now, acceptsAttacks);
            }
            tracker.Advance(now);
            await Task.Delay(5, token).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        snd_midi_event_free(decoder);
        snd_seq_port_info_free(portInfo);
        snd_seq_close(sequencer);
    }

    [DllImport(Library)] private static extern int snd_seq_open(out nint seq, string name, int streams, int mode);
    [DllImport(Library)] private static extern int snd_seq_close(nint seq);
    [DllImport(Library)] private static extern int snd_seq_set_client_name(nint seq, string name);
    [DllImport(Library)] private static extern int snd_seq_create_simple_port(nint seq, string name, uint caps, uint type);
    [DllImport(Library)] private static extern int snd_seq_connect_from(nint seq, int destination, int client, int port);
    [DllImport(Library)] private static extern int snd_seq_event_input(nint seq, out nint midiEvent);
    [DllImport(Library)] private static extern int snd_seq_client_info_malloc(out nint info);
    [DllImport(Library)] private static extern void snd_seq_client_info_free(nint info);
    [DllImport(Library)] private static extern void snd_seq_client_info_set_client(nint info, int client);
    [DllImport(Library)] private static extern int snd_seq_client_info_get_client(nint info);
    [DllImport(Library)] private static extern nint snd_seq_client_info_get_name(nint info);
    [DllImport(Library)] private static extern int snd_seq_query_next_client(nint seq, nint info);
    [DllImport(Library)] private static extern int snd_seq_port_info_malloc(out nint info);
    [DllImport(Library)] private static extern void snd_seq_port_info_free(nint info);
    [DllImport(Library)] private static extern void snd_seq_port_info_set_client(nint info, int client);
    [DllImport(Library)] private static extern void snd_seq_port_info_set_port(nint info, int port);
    [DllImport(Library)] private static extern int snd_seq_port_info_get_port(nint info);
    [DllImport(Library)] private static extern uint snd_seq_port_info_get_type(nint info);
    [DllImport(Library)] private static extern uint snd_seq_port_info_get_capability(nint info);
    [DllImport(Library)] private static extern int snd_seq_query_next_port(nint seq, nint info);
    [DllImport(Library)] private static extern int snd_seq_get_any_port_info(nint seq, int client, int port, nint info);
    [DllImport(Library)] private static extern int snd_midi_event_new(nuint size, out nint decoder);
    [DllImport(Library)] private static extern void snd_midi_event_free(nint decoder);
    [DllImport(Library)] private static extern void snd_midi_event_no_status(nint decoder, int on);
    [DllImport(Library)] private static extern nint snd_midi_event_decode(nint decoder, [Out] byte[] buffer, nint size, nint midiEvent);
}
