using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Piano;

internal sealed record AudioInput(string Id, string Name);
internal sealed record AudioInputs(AudioInput[] Sources, string DefaultId);

internal static class PulseAudio
{
    public static async Task<AudioInputs> ListInputsAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var sources = await QueryAsync(deadline.Token, "--format=json", "list", "sources").ConfigureAwait(false);
        var defaultId = await QueryAsync(deadline.Token, "get-default-source").ConfigureAwait(false);
        return new(ParseInputs(sources), defaultId.Trim());
    }

    internal static AudioInput[] ParseInputs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var inputs = new List<AudioInput>();
        foreach (var source in doc.RootElement.EnumerateArray())
        {
            var id = source.GetProperty("name").GetString();
            if (string.IsNullOrEmpty(id) || id.EndsWith(".monitor", StringComparison.Ordinal) || IsMonitor(source))
                continue;
            var label = source.TryGetProperty("description", out var description) ? description.GetString() : null;
            inputs.Add(new(id, string.IsNullOrWhiteSpace(label) ? id : label));
        }
        return [.. inputs];
    }

    private static bool IsMonitor(JsonElement source)
    {
        if (source.TryGetProperty("properties", out var properties) &&
            properties.TryGetProperty("device.class", out var deviceClass) && deviceClass.GetString() == "monitor")
            return true;
        return source.TryGetProperty("monitor_source", out var monitor) && monitor.ValueKind == JsonValueKind.String &&
            monitor.GetString() is not (null or "" or "n/a");
    }

    public static async Task ListenAsync(AudioInput input, Func<float> gate, IProgress<AudioFrame> frames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Start("parec", "--record", "--raw", $"--device={input.Id}",
            "--client-name=ATOMIC Piano", "--stream-name=Piano note detection", "--property=stream.dont-move=true",
            "--property=node.dont-fallback=true", "--property=node.dont-reconnect=true", "--format=s16le",
            "--channels=1", $"--rate={PitchDetector.SampleRate}", "--latency-msec=30", "--process-time-msec=20");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            var detector = new PitchDetector();
            var polyphonic = new PolyphonicDetector();
            var tracker = new PolyphonicNoteTracker();
            var bytes = new byte[PitchDetector.HopSize * sizeof(short)];
            var window = new float[PolyphonicDetector.WindowSize];
            var count = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("No audio is arriving from this input. Check the connection and try again.");
                }
                catch (EndOfStreamException)
                {
                    throw new IOException(CaptureError(await errors.WaitAsync(deadline.Token).ConfigureAwait(false)));
                }
                deadline.CancelAfter(Timeout.Infinite);
                cancellationToken.ThrowIfCancellationRequested();

                Array.Copy(window, PitchDetector.HopSize, window, 0, window.Length - PitchDetector.HopSize);
                var level = ReadHop(bytes, window.AsSpan(^PitchDetector.HopSize));
                count = Math.Min(count + PitchDetector.HopSize, window.Length);
                PianoNote[] detected = [];
                if (level >= gate())
                {
                    // The YIN detector is the more reliable judge of a single
                    // note. When the spectral detector hears several notes at
                    // once, its set wins; otherwise fall back to YIN.
                    var mono = count >= PitchDetector.WindowSize
                        ? detector.Detect(window.AsSpan(window.Length - PitchDetector.WindowSize))
                        : null;
                    var several = count == window.Length ? polyphonic.Detect(window) : [];
                    detected = several.Length > 1 || mono is null ? several : [mono.Value];
                }
                frames.Report(tracker.Update(detected, level));
            }
        }
        finally
        {
            await StopAsync(process).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
    }

    private static float ReadHop(ReadOnlySpan<byte> bytes, Span<float> destination)
    {
        float sum = 0, power = 0;
        for (var i = 0; i < destination.Length; i++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(bytes[(i * sizeof(short))..]) / 32768f;
            destination[i] = sample;
            sum += sample;
            power += sample * sample;
        }
        var mean = sum / destination.Length;
        return MathF.Sqrt(MathF.Max(0, power / destination.Length - mean * mean));
    }

    private static string CaptureError(string error) => string.IsNullOrWhiteSpace(error)
        ? "The microphone disconnected. Refresh the microphone list to reconnect."
        : $"Could not listen to this input. {error.Trim()}";

    private static async Task<string> QueryAsync(CancellationToken token, params string[] arguments)
    {
        token.ThrowIfCancellationRequested();
        using var process = Start("pactl", arguments);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException($"Could not list microphones. {(await errors.ConfigureAwait(false)).Trim()}");
            return await output.ConfigureAwait(false);
        }
        finally
        {
            await StopAsync(process).ConfigureAwait(false);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
        }
    }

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
