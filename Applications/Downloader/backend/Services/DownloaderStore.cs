using System.Text.Json;

namespace Atomic.Downloader.Services;

/// <summary>Preferences and restored torrent bookkeeping, kept beside the engine state.</summary>
public sealed class DownloaderStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();
    private DownloaderStateFile _state;

    public DownloaderStore(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        _path = Path.Combine(stateDirectory, "library.json");
        var previous = Path.Combine(stateDirectory, "swarm.json");
        if (!File.Exists(_path) && File.Exists(previous)) File.Move(previous, _path);
        _state = Load();
    }

    public DownloaderPreferences Preferences => _state.Preferences;

    public IReadOnlyList<TorrentRecord> Records => _state.Torrents;

    public TorrentRecord? Find(string id) => _state.Torrents.FirstOrDefault(record => record.Id == id);

    public void Remember(TorrentRecord record)
    {
        lock (_gate)
        {
            var existing = Find(record.Id);
            if (existing is null)
            {
                _state.Torrents.Add(record);
            }
            else
            {
                existing.Source = record.Source;
                existing.DownloadDirectory = record.DownloadDirectory;
                existing.AddedAt = record.AddedAt;
            }
            Save();
        }
    }

    public void Forget(string id)
    {
        lock (_gate)
        {
            _state.Torrents.RemoveAll(record => record.Id == id);
            Save();
        }
    }

    public void SetPaused(string id, bool paused)
    {
        lock (_gate)
        {
            var record = Find(id);
            if (record is null) return;
            record.Paused = paused;
            Save();
        }
    }

    public void UpdatePreferences(Action<DownloaderPreferences> update)
    {
        lock (_gate)
        {
            update(_state.Preferences);
            Save();
        }
    }

    public static string DefaultDownloadDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrEmpty(home) ? "/tmp" : home, "Downloads", "ATOMIC Downloader");
    }

    private DownloaderStateFile Load()
    {
        if (!File.Exists(_path)) return new DownloaderStateFile();
        try
        {
            return JsonSerializer.Deserialize<DownloaderStateFile>(File.ReadAllText(_path), JsonOptions) ?? new DownloaderStateFile();
        }
        catch (JsonException)
        {
            return new DownloaderStateFile();
        }
    }

    private void Save()
    {
        var temporary = _path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state, JsonOptions));
        File.Move(temporary, _path, overwrite: true);
    }
}

public sealed class DownloaderStateFile
{
    public DownloaderPreferences Preferences { get; set; } = new();
    public List<TorrentRecord> Torrents { get; set; } = [];
}

public sealed class DownloaderPreferences
{
    public string DownloadDirectory { get; set; } = DownloaderStore.DefaultDownloadDirectory();

    public long DownloadLimit { get; set; }

    public long UploadLimit { get; set; }

    public bool AllowDht { get; set; } = true;

    public bool AllowLocalPeerDiscovery { get; set; } = true;

    public int ListenPort { get; set; }
}

public sealed class TorrentRecord
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "";
    public string DownloadDirectory { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public bool Paused { get; set; }
}
