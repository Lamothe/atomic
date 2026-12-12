using System.Text.Json;

namespace Atomic.Swarm.Services;

/// <summary>Preferences and restored torrent bookkeeping, kept beside the engine state.</summary>
public sealed class SwarmStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();
    private SwarmStateFile _state;

    public SwarmStore(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        _path = Path.Combine(stateDirectory, "swarm.json");
        _state = Load();
    }

    public SwarmPreferences Preferences => _state.Preferences;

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

    public bool MarkComplete(string id, DateTimeOffset completedAt)
    {
        lock (_gate)
        {
            var record = Find(id);
            if (record is null || record.CompletedAt is not null) return false;
            record.CompletedAt = completedAt;
            Save();
            return true;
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

    public void UpdatePreferences(Action<SwarmPreferences> update)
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
        return Path.Combine(string.IsNullOrEmpty(home) ? "/tmp" : home, "Downloads", "Swarm");
    }

    private SwarmStateFile Load()
    {
        if (!File.Exists(_path)) return new SwarmStateFile();
        try
        {
            return JsonSerializer.Deserialize<SwarmStateFile>(File.ReadAllText(_path), JsonOptions) ?? new SwarmStateFile();
        }
        catch (JsonException)
        {
            return new SwarmStateFile();
        }
    }

    private void Save()
    {
        var temporary = _path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state, JsonOptions));
        File.Move(temporary, _path, overwrite: true);
    }
}

public sealed class SwarmStateFile
{
    public SwarmPreferences Preferences { get; set; } = new();
    public List<TorrentRecord> Torrents { get; set; } = [];
}

public sealed class SwarmPreferences
{
    public string DownloadDirectory { get; set; } = SwarmStore.DefaultDownloadDirectory();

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
