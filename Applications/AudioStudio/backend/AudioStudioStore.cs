using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atomic.AudioStudio.Backend;

/// <summary>User-isolated manifests and immutable assets. Unreferenced uploads are retained in v1.</summary>
public sealed class AudioStudioStore(string directory)
{
    public const long MaxAssetBytes = 128L * 1024 * 1024;
    public const int MaxManifestBytes = 2 * 1024 * 1024;
    public const int MaxTracks = 64;
    public const int MaxClips = 1024;
    public const double MaxTimelineSeconds = 1200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.GetFullPath(directory);
    private readonly SemaphoreSlim _manifestLock = new(1, 1);

    private string UserDirectory(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 1024)
        {
            throw new ArgumentException("A stable user identifier is required.");
        }
        return Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId))));
    }

    private string ProjectPath(string userId, Guid id) => Path.Combine(UserDirectory(userId), "projects", id.ToString("D") + ".json");
    public string AssetPath(string userId, Guid id)
    {
        var path = Path.Combine(UserDirectory(userId), "assets", id.ToString("D") + ".wav");
        if (id == Guid.Empty || !File.Exists(path))
        {
            throw new KeyNotFoundException("Audio asset not found.");
        }
        return path;
    }

    public async Task<AudioStudioProject> ReadAsync(string userId, Guid id, CancellationToken cancellationToken = default)
        => (await ReadWithRevisionAsync(userId, id, cancellationToken)).Project;

    public async Task<(AudioStudioProject Project, string ETag)> ReadWithRevisionAsync(string userId, Guid id, CancellationToken cancellationToken = default)
    {
        await _manifestLock.WaitAsync(cancellationToken);
        try
        {
            var path = ProjectPath(userId, id);
            if (!File.Exists(path))
            {
                throw new KeyNotFoundException("Audio project not found.");
            }
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var project = JsonSerializer.Deserialize<AudioStudioProject>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Invalid audio project document.");
            Validate(userId, id, project);
            return (project, Revision(bytes));
        }
        finally
        {
            _manifestLock.Release();
        }
    }

    private static string Revision(byte[] bytes) => "\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"";

    public async Task<IReadOnlyList<AudioStudioProjectSummary>> ListAsync(string userId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(UserDirectory(userId), "projects");
        if (!Directory.Exists(path))
        {
            return [];
        }
        var result = new List<AudioStudioProjectSummary>();
        foreach (var file in Directory.EnumerateFiles(path, "*.json"))
        {
            if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id))
            {
                var project = await ReadAsync(userId, id, cancellationToken);
                result.Add(new(project.Id, project.Name, File.GetLastWriteTimeUtc(file)));
            }
        }
        return result.OrderByDescending(project => project.UpdatedAt).ToArray();
    }

    // A matching strong ETag is required for updates; createOnly represents If-None-Match: *.
    public async Task<string> SaveAsync(string userId, Guid id, AudioStudioProject project,
        string? expectedETag = null, bool createOnly = false, CancellationToken cancellationToken = default)
    {
        Validate(userId, id, project);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(project, JsonOptions);
        if (bytes.Length > MaxManifestBytes)
        {
            throw new AudioStudioSizeException();
        }
        var path = ProjectPath(userId, id);
        await _manifestLock.WaitAsync(cancellationToken);
        try
        {
            var exists = File.Exists(path);
            if (createOnly ? exists || expectedETag is not null : !exists || expectedETag is null)
            {
                throw new AudioStudioRevisionException();
            }
            if (exists && !string.Equals(expectedETag, Revision(await File.ReadAllBytesAsync(path, cancellationToken)), StringComparison.Ordinal))
            {
                throw new AudioStudioRevisionException();
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    stream.Flush(true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, path, true);
                return Revision(bytes);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            _manifestLock.Release();
        }
    }

    public void Validate(string userId, Guid id, AudioStudioProject project)
    {
        if (project is null || project.Version != 1 || id == Guid.Empty || project.Id != id)
        {
            throw new ArgumentException("A version-1 manifest with matching non-empty project ID is required.");
        }
        ValidateName(project.Name);
        if (project.Metronome is { } metronome && (!InRange(metronome.Bpm, 30, 240)
            || metronome.BeatsPerBar is < 1 or > 12 || !InRange(metronome.Volume, 0, 1)
            || metronome.CountInBars is < 0 or > 2))
        {
            throw new ArgumentException("Invalid metronome settings.");
        }
        ValidateEq(project.MasterEq);
        if (project.Tracks is null || project.Tracks.Length > MaxTracks)
        {
            throw new ArgumentException($"A project supports at most {MaxTracks} tracks.");
        }
        var trackIds = new HashSet<string>(StringComparer.Ordinal);
        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        var assets = new Dictionary<Guid, (double Duration, uint SampleRate)>();
        foreach (var track in project.Tracks)
        {
            if (track is null)
            {
                throw new ArgumentException("Tracks cannot be null.");
            }
            if (track.Eq is { } eq)
            {
                ValidateEq(eq);
            }
            ValidateName(track.Id);
            ValidateName(track.Name);
            if (!trackIds.Add(track.Id) || !InRange(track.Volume, 0, 2) || !InRange(track.Pan, -1, 1) || !InRange(track.Reverb, 0, 1)
                || track.Clips is null || track.Clips.Length > MaxClips)
            {
                throw new ArgumentException("Invalid track mix, identifier or clips.");
            }
            foreach (var clip in track.Clips)
            {
                if (clip is null)
                {
                    throw new ArgumentException("Clips cannot be null.");
                }
                ValidateName(clip.Id);
                if (!clipIds.Add(clip.Id) || clipIds.Count > MaxClips || !Time(clip.Start) || !Time(clip.Offset) || !Time(clip.Duration)
                    || clip.Duration <= 0 || clip.Start + clip.Duration > MaxTimelineSeconds
                    || !double.IsFinite(clip.Offset + clip.Duration))
                {
                    throw new ArgumentException("Invalid clip identifier or times.");
                }
                try
                {
                    if (!assets.TryGetValue(clip.AssetId, out var asset))
                    {
                        using var stream = File.OpenRead(AssetPath(userId, clip.AssetId));
                        asset = ValidateWave(stream);
                        assets.Add(clip.AssetId, asset);
                    }
                    if (clip.Offset + clip.Duration > asset.Duration + 1d / asset.SampleRate)
                    {
                        throw new ArgumentException("A clip extends beyond its audio asset.");
                    }
                }
                catch (KeyNotFoundException)
                {
                    throw new ArgumentException("A clip references an unavailable audio asset.");
                }
            }
        }
    }

    private static void ValidateEq(AudioStudioEqSettings eq)
    {
        if (eq is null || !InRange(eq.HighPass, 20, 500) || !InRange(eq.LowGain, -12, 12)
            || !InRange(eq.MidGain, -12, 12) || !InRange(eq.MidFrequency, 200, 8000)
            || !InRange(eq.HighGain, -12, 12))
        {
            throw new ArgumentException("Invalid EQ settings.");
        }
    }

    private static bool InRange(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
    private static bool Time(double value) => double.IsFinite(value) && value >= 0;
    private static void ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Names and track/clip identifiers must contain 1–120 non-control characters.");
        }
    }

    public async Task<Guid> AddAssetAsync(string userId, Stream input, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(UserDirectory(userId), "assets");
        Directory.CreateDirectory(path);
        var id = Guid.NewGuid();
        var temporary = Path.Combine(path, id.ToString("D") + ".tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += count;
                    if (total > MaxAssetBytes)
                    {
                        throw new AudioStudioSizeException();
                    }
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                }
                ValidateWave(output);
                output.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, Path.Combine(path, id.ToString("D") + ".wav"));
            return id;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static (double Duration, uint SampleRate) ValidateWave(Stream stream)
    {
        stream.Position = 0;
        Span<byte> header = stackalloc byte[12];
        if (stream.Length < 44)
        {
            throw new ArgumentException("A complete PCM or floating-point RIFF WAV is required.");
        }
        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]) != stream.Length - 8)
        {
            throw new ArgumentException("Invalid WAV header or length.");
        }
        var formatFound = false;
        var dataFound = false;
        ushort alignment = 0;
        uint sampleRate = 0;
        double duration = 0;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        while (stream.Position < stream.Length)
        {
            if (stream.Length - stream.Position < 8)
            {
                throw new ArgumentException("Invalid WAV chunk.");
            }
            stream.ReadExactly(chunk);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var end = stream.Position + length + (length % 2);
            if (end > stream.Length)
            {
                throw new ArgumentException("Truncated WAV chunk.");
            }
            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                if (formatFound || length < 16)
                {
                    throw new ArgumentException("Invalid WAV format chunk.");
                }
                stream.ReadExactly(format);
                var code = BinaryPrimitives.ReadUInt16LittleEndian(format);
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
                var rate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
                var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
                alignment = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);
                if (channels is < 1 or > 32 || rate is < 1 or > 384000 || (code != 1 && code != 3)
                    || (code == 1 && bits is not (8 or 16 or 24 or 32)) || (code == 3 && bits is not (32 or 64))
                    || alignment != channels * (bits / 8) || byteRate != rate * alignment)
                {
                    throw new ArgumentException("Unsupported WAV sample format.");
                }
                sampleRate = rate;
                formatFound = true;
            }
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                if (!formatFound || dataFound || length == 0 || length % alignment != 0)
                {
                    throw new ArgumentException("Invalid WAV sample data.");
                }
                duration = (double)(length / alignment) / sampleRate;
                if (duration > MaxTimelineSeconds)
                {
                    throw new ArgumentException("WAV assets must not exceed 1200 seconds.");
                }
                dataFound = true;
            }
            stream.Position = end;
        }
        if (!formatFound || !dataFound)
        {
            throw new ArgumentException("WAV format and sample data are required.");
        }
        return (duration, sampleRate);
    }
}

public sealed class AudioStudioSizeException : Exception;

public sealed class AudioStudioRevisionException : Exception;
