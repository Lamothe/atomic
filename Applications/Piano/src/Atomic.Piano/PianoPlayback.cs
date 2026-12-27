using System.Threading.Channels;

namespace Atomic.Piano;

/// <summary>Mixes notes and schedules song previews on the audio worker, never on GTK.</summary>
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
        Action<PianoNote, bool> setKey = mixer.SetKey;
        PreviewPlayback? current = null;
        try
        {
            while (await commands.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                ReadCommands();
                if (current is null && !mixer.IsSounding)
                    continue;

                using var stream = new PulseOutput();
                // Write enough idle audio for the last release tail to reach the device before closing.
                var silentBlocks = 0;
                while (silentBlocks < 35)
                {
                    token.ThrowIfCancellationRequested();
                    ReadCommands();
                    if (current is not null && !current.AdvanceBlock(setKey))
                        current = null;
                    silentBlocks = current is not null || mixer.IsSounding ? 0 : silentBlocks + 1;
                    mixer.Render(pcm);
                    stream.Write(pcm);
                }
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
            current?.Stop(setKey);
        }

        void ReadCommands()
        {
            while (commands.Reader.TryRead(out var command))
            {
                switch (command)
                {
                    case KeyChange key: setKey(key.Note, key.Pressed); break;
                    case Start start:
                        current?.Stop(setKey);
                        current = start.Preview;
                        break;
                    case Stop stop when current == stop.Preview:
                        current.Stop(setKey);
                        current = null;
                        break;
                    case SpeedChange change when current == change.Preview:
                        current.ChangeSpeed(change.Speed);
                        break;
                }
            }
        }
    }
}
