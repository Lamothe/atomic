using System.IO.Compression;
using System.Text;

namespace Atomic.AudioStudio.Backend;

/// <summary>A portable project: a versioned JSON manifest and one WAV per referenced asset.</summary>
internal static class AudioStudioProjectFile
{
    private const string ManifestName = "project.json";
    // The renderer already limits decoded audio to 512 MiB. Allow bounded room for PCM/float WAV and ZIP overhead.
    internal const long MaxFileBytes = 768L * 1024 * 1024;
    internal const long MaxRequestBytes = MaxFileBytes + 2 * 1024 * 1024;
    private static string AssetName(Guid id) => $"audio/{id:D}.wav";

    internal static string SelectedPath(HttpRequest request)
    {
        var value = request.Headers["X-Audio-Studio-Project-Path"].ToString();
        if (string.IsNullOrEmpty(value)) throw new KeyNotFoundException("No project file was selected.");
        var path = Encoding.UTF8.GetString(Convert.FromBase64String(value));
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".atomicstudio", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an .atomicstudio project file.");
        return path;
    }

    private static ZipArchive Open(string path)
    {
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length > MaxFileBytes) throw new AudioStudioSizeException();
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch { stream.Dispose(); throw; }
    }

    private static ZipArchiveEntry Entry(ZipArchive archive, string name, long limit)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"The project is missing {name}.");
        if (entry.Length < 0 || entry.Length > limit) throw new AudioStudioSizeException();
        return entry;
    }

    internal static async Task<AudioStudioProject> ReadAsync(string path, CancellationToken ct)
    {
        using var archive = Open(path);
        if (archive.Entries.Count > AudioStudioStore.MaxClips + 1 ||
            archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count)
            throw new InvalidDataException("This project has too many or duplicate entries.");
        var unpackedBytes = archive.Entries.Sum(entry => entry.Length);
        if (unpackedBytes < 0 || unpackedBytes > MaxFileBytes) throw new AudioStudioSizeException();
        using var manifest = await ReadEntryAsync(Entry(archive, ManifestName, AudioStudioStore.MaxManifestBytes), ct);
        var project = await AudioStudioStore.ReadManifestAsync(manifest, ct);
        // Validate against the packaged audio before the editor replaces the current project.
        AudioStudioStore.Validate(project, id => ReadEntry(Entry(archive, AssetName(id), AudioStudioStore.MaxAssetBytes)));
        return project;
    }

    private static MemoryStream ReadEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("An entry is larger than declared.");
        return new MemoryStream(bytes, writable: false);
    }

    private static async Task<MemoryStream> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        using var input = entry.Open();
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
        await input.ReadExactlyAsync(bytes, ct);
        if (input.ReadByte() != -1) throw new InvalidDataException("An entry is larger than declared.");
        return new MemoryStream(bytes, writable: false);
    }

    internal static async Task WriteAssetAsync(string path, Guid id, HttpResponse response, CancellationToken ct)
    {
        using var archive = Open(path);
        using var wav = await ReadEntryAsync(Entry(archive, AssetName(id), AudioStudioStore.MaxAssetBytes), ct);
        response.ContentType = "audio/wav";
        response.ContentLength = wav.Length;
        await wav.CopyToAsync(response.Body, ct);
    }

    internal readonly record struct FileVersion(long Length, DateTime Modified, DateTime Created);

    internal static FileVersion? Version(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
    }

    internal static async Task SaveAsync(string path, FileVersion? expected, IFormFileCollection files, CancellationToken ct)
    {
        if (files.Count == 0 || files.Count > AudioStudioStore.MaxClips + 1 || files.Sum(file => file.Length) > MaxFileBytes)
            throw new AudioStudioSizeException();
        var byName = new Dictionary<string, IFormFile>(StringComparer.Ordinal);
        foreach (var file in files)
            if (!byName.TryAdd(file.Name, file)) throw new ArgumentException("Duplicate project file entries.");
        if (!byName.Remove(ManifestName, out var manifest)) throw new ArgumentException("The project manifest is missing.");
        if (manifest.Length > AudioStudioStore.MaxManifestBytes) throw new AudioStudioSizeException();
        await using var input = manifest.OpenReadStream();
        var project = await AudioStudioStore.ReadManifestAsync(input, ct);
        var used = new Dictionary<Guid, IFormFile>();
        AudioStudioStore.Validate(project, id =>
        {
            if (!byName.TryGetValue(AssetName(id), out var audio)) throw new KeyNotFoundException();
            if (audio.Length > AudioStudioStore.MaxAssetBytes) throw new AudioStudioSizeException();
            used.Add(id, audio);
            return audio.OpenReadStream();
        });
        if (used.Count != byName.Count) throw new ArgumentException("The project contains unexpected audio files.");

        // Publish beside the destination, so a failed or cancelled write never clobbers the old file.
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".atomicstudio-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var entry = archive.CreateEntry(ManifestName, CompressionLevel.Fastest).Open())
                        await entry.WriteAsync(AudioStudioStore.WriteManifest(project), ct);
                    foreach (var (id, audio) in used)
                    {
                        using var entry = archive.CreateEntry(AssetName(id), CompressionLevel.NoCompression).Open();
                        await audio.CopyToAsync(entry, ct);
                    }
                }
                output.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            if (Version(path) != expected) throw new AudioStudioFileChangedException();
            File.Move(temp, path, overwrite: expected is not null);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class AudioStudioFileChangedException() : Exception(
    "The project file changed while saving. Use Save As to keep your edits, or reopen the file.");
