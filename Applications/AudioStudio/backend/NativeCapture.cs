using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Atomic.AudioStudio.Backend;

internal sealed record CaptureSource(string Name, string Label, string[] Channels);
internal sealed record CaptureRequest(string Source, int[] Channels, int MaxFrames);
internal sealed record CaptureAsset(int Channel, Guid AssetId, int Peak);
internal sealed record CaptureTake(int SampleRate, int Frames, CaptureAsset[] Assets);
internal sealed class CaptureException(string message) : Exception(message);

internal sealed class NativeCapture(AudioStudioStore store, IHostApplicationLifetime lifetime)
{
    private const int SampleRate = 48_000;
    private const int MaxFrames = SampleRate * 600;
    private readonly object gate = new();
    private Session? current;

    public async Task<CaptureSource[]> SourcesAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) return [];

        using var process = Launch("pw-dump", []);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string output;
        try
        {
            var read = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            output = await read;
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new CaptureException($"PipeWire input discovery failed. {(await errors).Trim()}");
            await errors;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CaptureException("PipeWire did not respond while listing audio inputs.");
        }
        finally
        {
            Kill(process);
        }

        using var json = JsonDocument.Parse(output);
        var sources = new List<CaptureSource>();
        foreach (var entry in json.RootElement.EnumerateArray())
        {
            if (!entry.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
                || !info.TryGetProperty("props", out var props) || props.ValueKind != JsonValueKind.Object
                || Text(props, "media.class") != "Audio/Source" || Text(props, "node.name") is not { } name
                || !int.TryParse(Text(props, "audio.channels"), out var count) || count is < 1 or > 64)
                continue;

            var positions = (Text(props, "audio.position") ?? "").Trim(' ', '[', ']').Split(
                [',', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (positions.Length == 0 && count == 1) positions = ["MONO"];
            if (positions.Length == 0 && count == 2) positions = ["FL", "FR"];
            if (positions.Length != count || positions.Any(position => !position.All(char.IsAsciiLetterOrDigit)))
                continue;

            sources.Add(new CaptureSource(name, Text(props, "node.description") ?? name, positions));
        }
        return [.. sources.OrderBy(source => source.Label, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task MonitorAsync(string name, int rate, HttpResponse response, CancellationToken ct)
    {
        if (rate is < 8000 or > 192000) throw new CaptureException("The playback sample rate is unsupported.");
        var source = await FindSourceAsync(name, ct);
        using var process = StartRecorder(source, rate);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        var stream = process.StandardOutput.BaseStream;
        var errors = process.StandardError.ReadToEndAsync(stopping.Token);
        var stride = source.Channels.Length * 2;
        var buffer = new byte[Math.Max(1, rate / 100) * stride];
        try
        {
            int count;
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
            {
                startup.CancelAfter(TimeSpan.FromSeconds(6));
                try { count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, startup.Token); }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                { throw new CaptureException("No audio arrived from the monitor input."); }
            }

            if (count == 0)
            {
                var diagnostic = (await errors).Trim();
                throw new CaptureException(diagnostic.Length == 0 ? "No audio arrived from the monitor input." : diagnostic);
            }

            response.ContentType = "application/octet-stream";
            while (count > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, count), stopping.Token);
                await response.Body.FlushAsync(stopping.Token);
                count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, stopping.Token);
            }
        }
        finally { Kill(process); }
    }

    private async Task<CaptureSource> FindSourceAsync(string name, CancellationToken ct) =>
        (await SourcesAsync(ct)).FirstOrDefault(source => source.Name == name)
            ?? throw new CaptureException("The selected PipeWire input is unavailable. Refresh the input list.");

    private static Process StartRecorder(CaptureSource source, int sampleRate) => Launch("pw-record", [
        "--raw", "--format", "s16", "--rate", Number(sampleRate),
        "--channels", Number(source.Channels.Length), "--channel-map", string.Join(',', source.Channels),
        "--target", source.Name, "--latency", "20ms",
        "--properties", "{\"node.dont-fallback\":true,\"node.dont-reconnect\":true,\"stream.dont-remix\":true}",
        "-"
    ]);

    public async Task<Guid> StartAsync(string userId, CaptureRequest request, CancellationToken cancellationToken)
    {
        var source = await FindSourceAsync(request.Source, cancellationToken);
        if (request.Channels is not { Length: > 0 and <= 64 } || request.Channels.Distinct().Count() != request.Channels.Length
            || request.Channels.Any(channel => channel < 0 || channel >= source.Channels.Length))
            throw new CaptureException("Choose a different available input channel for each armed track.");
        if (request.MaxFrames is < 1 or > MaxFrames || (long)request.MaxFrames * request.Channels.Length * 4 > 512L * 1024 * 1024)
            throw new CaptureException("The requested take exceeds the recording limits.");

        Session session;
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current is { Completion.IsCompleted: false })
                throw new CaptureException("A PipeWire recording is already active.");

            var process = StartRecorder(source, SampleRate);
            session = new Session(process);
            session.Completion = CaptureAsync(userId, session, source.Channels.Length, request);
            current = session;
        }

        try
        {
            await session.Ready.Task.WaitAsync(TimeSpan.FromSeconds(6), cancellationToken);
            return session.Id;
        }
        catch (TimeoutException)
        {
            session.Stop();
            throw new CaptureException("No audio frames arrived from the selected input. Check that it is connected and try again.");
        }
        catch (OperationCanceledException)
        {
            session.Stop();
            throw;
        }
    }

    public bool IsFinished(Guid id) => Find(id).Completion.IsCompleted;

    public Task<CaptureTake> StopAsync(Guid id)
    {
        var session = Find(id);
        session.Stop();
        return session.Completion;
    }

    private Session Find(Guid id)
    {
        lock (gate)
        {
            return current?.Id == id ? current : throw new KeyNotFoundException("Recording session not found.");
        }
    }

    private async Task<CaptureTake> CaptureAsync(string owner, Session session, int inputChannels, CaptureRequest request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, session.StopTimeout.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds((double)request.MaxFrames / SampleRate + 8));
        var ct = timeout.Token;
        var files = new List<FileStream>();
        var peaks = new int[request.Channels.Length];
        var errors = session.Process.StandardError.ReadToEndAsync();
        try
        {
            foreach (var channel in request.Channels)
            {
                var path = Path.Combine(Path.GetTempPath(), $"audio-studio-{session.Id:N}-{channel}.wav");
                var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                files.Add(file);
                file.Position = 44;
            }

            var stream = session.Process.StandardOutput.BaseStream;
            const int blockFrames = 2048;
            var stride = inputChannels * 2;
            var input = new byte[blockFrames * stride];
            var mono = new byte[blockFrames * 2];
            var carried = 0;
            var frames = 0;
            while (frames < request.MaxFrames)
            {
                var count = await stream.ReadAsync(input.AsMemory(carried), ct);
                if (count == 0) break;
                var length = count + carried;
                var complete = length / stride;
                var batch = Math.Min(complete, request.MaxFrames - frames);
                if (batch > 0)
                {
                    session.Ready.TrySetResult();
                    for (var track = 0; track < files.Count; track++)
                    {
                        var sourceOffset = request.Channels[track] * 2;
                        peaks[track] = CopyChannel(input, stride, sourceOffset, mono, batch, peaks[track]);
                        await files[track].WriteAsync(mono.AsMemory(0, batch * 2), ct);
                    }
                    frames += batch;
                }
                carried = length % stride;
                input.AsSpan(length - carried, carried).CopyTo(input);
            }

            if (frames == request.MaxFrames)
            {
                session.Stop();
                // Finish consuming the recorder's pipe after the last frame we need.
                await stream.CopyToAsync(Stream.Null, ct);
            }
            await session.Process.WaitForExitAsync(ct);
            var diagnostic = (await errors).Trim();
            var exitCode = session.Process.ExitCode;
            // pw-record can return 1 after a handled interrupt while writing to stdout.
            var stoppedNormally = session.Stopping && diagnostic.Length == 0 && exitCode is 1 or 2 or 130;
            if (exitCode != 0 && !stoppedNormally)
                throw new CaptureException(diagnostic.Length == 0 ? $"The PipeWire recording process exited unexpectedly ({exitCode})." : diagnostic);
            if (frames == 0 || (!session.Stopping && frames < request.MaxFrames))
                throw new CaptureException(frames == 0 ? "No audio frames arrived from the selected input." : "The selected input disconnected during recording.");

            var results = new CaptureAsset[files.Count];
            for (var track = 0; track < files.Count; track++)
            {
                await WriteWavHeaderAsync(files[track], frames, lifetime.ApplicationStopping);
                files[track].Position = 0;
                var id = await store.AddAssetAsync(owner, files[track], lifetime.ApplicationStopping);
                results[track] = new CaptureAsset(request.Channels[track], id, peaks[track]);
            }
            return new CaptureTake(SampleRate, frames, results);
        }
        catch (OperationCanceledException) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            var error = new CaptureException("The PipeWire recording timed out. Check that the input is still connected.");
            session.Ready.TrySetException(error);
            throw error;
        }
        catch (Exception error)
        {
            session.Ready.TrySetException(error);
            throw;
        }
        finally
        {
            session.Dispose();
            foreach (var file in files) await file.DisposeAsync();
        }
    }

    private static int CopyChannel(byte[] input, int stride, int offset, byte[] output, int frames, int peak)
    {
        for (var frame = 0; frame < frames; frame++, offset += stride)
        {
            var sample = input.AsSpan(offset, 2);
            sample.CopyTo(output.AsSpan(frame * 2, 2));
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(sample)));
        }
        return peak;
    }

    private static async Task WriteWavHeaderAsync(FileStream file, int frames, CancellationToken ct)
    {
        using var header = new MemoryStream(44);
        using var writer = new BinaryWriter(header);
        writer.Write("RIFF"u8);
        writer.Write(36 + frames * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(frames * 2);
        file.Position = 0;
        await file.WriteAsync(header.GetBuffer().AsMemory(0, 44), ct);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? Text(JsonElement props, string key) => props.TryGetProperty(key, out var value) ? value.ToString() : null;

    internal static Process Launch(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // Electron's private API token is only needed by the .NET host.
        start.Environment.Remove("AUDIO_STUDIO_TOKEN");
        try { return Process.Start(start) ?? throw new CaptureException($"Could not start {program}."); }
        catch (Win32Exception) { throw new CaptureException($"Could not start {program}. Check that {program} is installed."); }
    }

    internal static void Kill(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        }
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    private sealed class Session(Process process) : IDisposable
    {
        private readonly object gate = new();
        private bool disposed;
        private int stopping;
        public Guid Id { get; } = Guid.NewGuid();
        public Process Process { get; } = process;
        public CancellationTokenSource StopTimeout { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CaptureTake> Completion { get; set; } = null!;
        public bool Stopping => Volatile.Read(ref stopping) != 0;

        public void Stop()
        {
            lock (gate)
            {
                if (disposed || Stopping) return;
                Volatile.Write(ref stopping, 1);
                if (!Process.HasExited) Signal(Process.Id, 2); // SIGINT lets pw-record finish writing the pipe.
                StopTimeout.CancelAfter(TimeSpan.FromSeconds(4));
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                Kill(Process);
                Process.Dispose();
                StopTimeout.Dispose();
            }
        }
    }
}
