using System.ComponentModel;
using System.Diagnostics;

namespace Atomic.Piano;

internal static class PulseAudio
{
    public static async Task ListenAsync(IProgress<AudioFrame> frames, InputSeekGate seek, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // With no explicit device, PulseAudio follows the system audio routing.
        using var process = Start("parec", "--record", "--raw",
            "--client-name=ATOMIC Piano", "--stream-name=Piano note detection",
            "--format=s16le", "--channels=1", $"--rate={PianoAudioAnalyser.SampleRate}", "--latency-msec=30", "--process-time-msec=20");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            var analyser = new PianoAudioAnalyser();
            var analysedEpoch = seek.Epoch;
            var bytes = new byte[PianoAudioAnalyser.HopBytes];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (true)
            {
                var epoch = seek.Epoch;
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("No audio is arriving from this input. Check the system input and try again.");
                }
                catch (EndOfStreamException)
                {
                    throw new IOException(CaptureError(await errors.WaitAsync(deadline.Token).ConfigureAwait(false)));
                }
                deadline.CancelAfter(Timeout.Infinite);
                cancellationToken.ThrowIfCancellationRequested();

                if (epoch != analysedEpoch)
                {
                    analyser.DiscardAttempt();
                    analysedEpoch = epoch;
                }
                var frame = analyser.Push(bytes);
                if (seek.Accepts(epoch))
                    frames.Report(frame with { InputEpoch = epoch });
            }
        }
        finally
        {
            await StopAsync(process).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
    }

    private static string CaptureError(string error) => string.IsNullOrWhiteSpace(error)
        ? "The system audio input disconnected. Try listening again."
        : $"Could not listen to this input. {error.Trim()}";

    private static Process Start(string command, params string[] arguments)
    {
        var info = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        try
        {
            return Process.Start(info) ?? throw new IOException($"Could not start {command}.");
        }
        catch (Win32Exception e)
        {
            throw new IOException($"Could not start {command}. Check that pulseaudio-utils is installed.", e);
        }
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
    }
}
