using System.Diagnostics;
using System.Threading.Channels;

namespace Atomic.Piano;

/// <summary>Routes song playback to the MIDI piano or the sampled audio engine, away from GTK.</summary>
internal sealed class PianoPlayback
{
    private abstract record Command;
    private sealed record KeyChange(PianoNote Note, bool Pressed) : Command;
    private sealed record Start(PreviewPlayback Preview) : Command;
    private sealed record Stop(PreviewPlayback Preview) : Command;
    private sealed record SpeedChange(PreviewPlayback Preview, PlaybackSpeed Speed) : Command;
    private readonly Channel<Command> commands = Channel.CreateUnbounded<Command>(new() { SingleReader = true });

    public PianoPlayback(IProgress<string> problems, CancellationToken cancellationToken) =>
        _ = Task.Run(() => PlayAsync(problems, cancellationToken));

    public void SetKey(PianoNote note, bool pressed) => commands.Writer.TryWrite(new KeyChange(note, pressed));

    public PreviewPlayback PlayPreview(Exercise exercise, int step = 0, PlaybackSpeed speed = PlaybackSpeed.Full)
    {
        var preview = new PreviewPlayback(new ExercisePreview(exercise, step), speed);
        if (!commands.Writer.TryWrite(new Start(preview)))
            preview.Stop((_, _) => { });
        return preview;
    }

    public void StopPreview(PreviewPlayback preview) => commands.Writer.TryWrite(new Stop(preview));
    public void ChangeSpeed(PreviewPlayback preview, PlaybackSpeed speed) => commands.Writer.TryWrite(new SpeedChange(preview, speed));

    private async Task PlayAsync(IProgress<string> problems, CancellationToken token)
    {
        var mixer = new PianoVoiceMixer();
        var pcm = new byte[PianoVoiceMixer.BlockSize * sizeof(short)];
        PulseOutput? stream = null;
        AlsaMidi? midi = null;
        PreviewPlayback? current = null;
        long midiStart = 0;
        var silentBlocks = 0;
        Action<PianoNote, byte> send = SendPreviewNote;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (current is null && stream is null && !mixer.IsSounding &&
                    !await commands.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    break;
                ReadCommands();
                if (midi is not null)
                {
                    try
                    {
                        if (!current!.AdvanceAt(Stopwatch.GetElapsedTime(midiStart).TotalSeconds, send))
                            StopCurrent();
                    }
                    catch (IOException)
                    {
                        FailMidiPlayback();
                    }
                    if (midi is not null)
                        await Task.Delay(3, token).ConfigureAwait(false);
                    continue;
                }
                if (current is null && stream is null && !mixer.IsSounding)
                    continue;

                stream ??= new PulseOutput();
                if (current is not null && !current.AdvanceBlock(send))
                    current = null;
                silentBlocks = current is not null || mixer.IsSounding ? 0 : silentBlocks + 1;
                mixer.Render(pcm);
                stream.Write(pcm);
                if (silentBlocks >= 35) // Let the final sample release reach the device.
                    CloseStream();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            problems.Report("Could not play piano sounds. Check that the system audio output is available.");
        }
        finally
        {
            commands.Writer.TryComplete();
            StopCurrent();
            CloseStream();
        }

        void SendPreviewNote(PianoNote note, byte velocity)
        {
            if (midi is { } output)
                output.SendNote(note, velocity);
            else
                mixer.SetKey(note, velocity != 0);
        }

        void CloseStream()
        {
            stream?.Dispose();
            stream = null;
            silentBlocks = 0;
        }

        void CloseMidi()
        {
            midi?.Dispose();
            midi = null;
        }

        void FailMidiPlayback()
        {
            current?.Fail("The connected piano stopped responding. Reconnect it or select Play again to use system sound.");
            current = null;
            CloseMidi();
        }

        void StopCurrent()
        {
            try
            {
                current?.Stop(send);
            }
            catch (IOException) when (midi is not null)
            {
                FailMidiPlayback();
            }
            finally
            {
                current = null;
                CloseMidi();
            }
        }

        void ReadCommands()
        {
            while (commands.Reader.TryRead(out var command))
            {
                switch (command)
                {
                    case KeyChange key when midi is null:
                        mixer.SetKey(key.Note, key.Pressed);
                        break;
                    case Start start:
                        StopCurrent();
                        current = start.Preview;
                        midi = AlsaMidi.TryOpenOutput();
                        if (midi is not null)
                        {
                            CloseStream();
                            mixer.Clear();
                            current.UseExternalOutput(midi.Name);
                            midiStart = Stopwatch.GetTimestamp();
                        }
                        break;
                    case Stop stop when current == stop.Preview:
                        StopCurrent();
                        break;
                    case SpeedChange change when current == change.Preview:
                        current.ChangeSpeed(change.Speed, midi is null ? null : Stopwatch.GetElapsedTime(midiStart).TotalSeconds);
                        break;
                }
            }
        }
    }
}
