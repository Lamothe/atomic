using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace Atomic.Piano;

/// <summary>Plays the sampled piano through the system output without blocking GTK.</summary>
internal sealed class PianoPlayback
{
    private readonly record struct KeyChange(PianoNote Note, bool Pressed);
    private readonly Channel<KeyChange> changes = Channel.CreateUnbounded<KeyChange>(new() { SingleReader = true });

    public PianoPlayback(IProgress<string> problems, CancellationToken cancellationToken) =>
        _ = Task.Run(() => PlayAsync(problems, cancellationToken));

    public void SetKey(PianoNote note, bool pressed) => changes.Writer.TryWrite(new(note, pressed));

    private async Task PlayAsync(IProgress<string> problems, CancellationToken token)
    {
        var mixer = new PianoVoiceMixer();
        var pcm = new byte[PianoVoiceMixer.BlockSize * sizeof(short)];
        try
        {
            while (await changes.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                if (!ReadKeys(mixer))
                    continue;
                await PlayStreamAsync(mixer, pcm, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            problems.Report("Could not play piano sounds. Check that the system audio output is available.");
        }
        finally
        {
            changes.Writer.TryComplete();
        }
    }

    private bool ReadKeys(PianoVoiceMixer mixer)
    {
        while (changes.Reader.TryRead(out var key))
            mixer.SetKey(key.Note, key.Pressed);
        return mixer.IsSounding;
    }

    private async Task PlayStreamAsync(PianoVoiceMixer mixer, byte[] pcm, CancellationToken token)
    {
        var start = new ProcessStartInfo("pacat")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "--playback", "--raw", "--format=s16le", "--channels=1",
                     $"--rate={PianoVoiceMixer.SampleRate}", "--client-name=ATOMIC Piano", "--stream-name=On-screen piano",
                     "--latency-msec=25", "--process-time-msec=10" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start pacat.");
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            var clock = Stopwatch.StartNew();
            var nextBlock = TimeSpan.Zero;
            var silentBlocks = 0;
            while (silentBlocks < 35)
            {
                token.ThrowIfCancellationRequested();
                silentBlocks = ReadKeys(mixer) ? 0 : silentBlocks + 1;
                mixer.Render(pcm);
                await process.StandardInput.BaseStream.WriteAsync(pcm, token).ConfigureAwait(false);
                // Pace the pipe so it cannot queue up a long delay before a key release.
                nextBlock += TimeSpan.FromMilliseconds(10);
                var delay = nextBlock - clock.Elapsed;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, token).ConfigureAwait(false);
                else if (delay < TimeSpan.FromMilliseconds(-30))
                    nextBlock = clock.Elapsed;
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException(await stderr.ConfigureAwait(false));
        }
        catch (TimeoutException e)
        {
            throw new IOException("Piano audio output did not finish.", e);
        }
        finally
        {
            // Killing on window close also unblocks any outstanding audio I/O.
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
        }
    }
}
