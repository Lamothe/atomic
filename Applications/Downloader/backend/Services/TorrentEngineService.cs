using MonoTorrent;
using MonoTorrent.Client;
using Atomic.Downloader.Models;

namespace Atomic.Downloader.Services;

/// <summary>
/// Owns the MonoTorrent engine and projects its state into the DTOs the UI consumes.
/// Every mutation is serialized: the engine and the on-disk catalogue must agree.
/// </summary>
public sealed class TorrentEngineService : IAsyncDisposable
{
    private const long MaxMetadataBytes = 32L * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DownloaderStore _store;
    private readonly string _statePath;
    private readonly string _stateDirectory;
    private readonly Action<string>? _onDownloadCompleted;
    private ClientEngine _engine;
    private Task? _saver;
    private bool _disposed;

    private TorrentEngineService(ClientEngine engine, DownloaderStore store, string stateDirectory,
        Action<string>? onDownloadCompleted)
    {
        _engine = engine;
        _store = store;
        _stateDirectory = stateDirectory;
        _onDownloadCompleted = onDownloadCompleted;
        _statePath = Path.Combine(stateDirectory, "engine.state");
    }

    public static async Task<TorrentEngineService> CreateAsync(string stateDirectory,
        Action<string>? onDownloadCompleted = null)
    {
        Directory.CreateDirectory(stateDirectory);
        var store = new DownloaderStore(stateDirectory);
        var statePath = Path.Combine(stateDirectory, "engine.state");
        var settings = EngineSettings(store.Preferences, stateDirectory);

        ClientEngine engine;
        if (File.Exists(statePath))
        {
            try
            {
                engine = await ClientEngine.RestoreStateAsync(statePath);
                await engine.UpdateSettingsAsync(settings);
            }
            catch (Exception)
            {
                engine = new ClientEngine(settings);
            }
        }
        else
        {
            engine = new ClientEngine(settings);
        }

        var service = new TorrentEngineService(engine, store, stateDirectory, onDownloadCompleted);

        // A state file written by an older session can miss a torrent whose
        // catalogue record survived, so reconcile the two before going online.
        foreach (var record in store.Records)
        {
            if (record.CompletedAt is not null) continue;

            var restored = engine.Torrents.FirstOrDefault(manager => Identifier(manager) == record.Id);
            if (restored is not null)
            {
                service.Track(restored, record.Id);
                continue;
            }
            try
            {
                await service.AddFromSourceAsync(LoadRecord(record), record.Source, record.DownloadDirectory,
                    record.Id, record.AddedAt, record.CompletedAt, start: false);
            }
            catch (Exception)
            {
                // A removed .torrent file or an unreachable magnet cannot be
                // restored. Keep the record so the user can remove it in the UI.
            }
        }

        await service._gate.WaitAsync();
        try
        {
            foreach (var manager in engine.Torrents.ToArray())
            {
                var record = store.Find(Identifier(manager));
                if (record is null || record.CompletedAt is not null)
                {
                    // Drop removed transfers and completed entries from older versions.
                    await manager.StopAsync();
                    await engine.RemoveAsync(manager, RemoveMode.KeepAllData);
                    continue;
                }

                if (!record.Paused)
                    await manager.StartAsync();
            }
            foreach (var record in store.Records.Where(record => record.CompletedAt is not null).ToArray())
                store.Forget(record.Id);

            await service.SaveAsync();
        }
        finally
        {
            service._gate.Release();
        }
        service._saver = Task.Run(service.SaveLoopAsync);
        return service;
    }

    public async Task<DownloaderStateDto> GetStateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var torrents = SnapshotAll();
            return new DownloaderStateDto(torrents, Stats(torrents), PreferencesDto());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentDetailsDto?> GetDetailsAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Find(id);
            return manager is null ? null : Details(manager);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentSummary> AddAsync(AddTorrentRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            var directory = ResolveDirectory(string.IsNullOrWhiteSpace(request.DownloadDirectory)
                ? _store.Preferences.DownloadDirectory : request.DownloadDirectory);
            string id;
            if (MagnetLink.TryParse(request.Source, out var magnet))
            {
                if (_engine.Contains(magnet.InfoHashes)) throw new InvalidOperationException("That magnet is already in ATOMIC Downloader.");
                id = magnet.InfoHashes.V1OrV2.ToHex();
                await AddFromSourceAsync(magnet, request.Source, directory, id,
                    DateTimeOffset.UtcNow, null, start: true);
            }
            else
            {
                var path = ResolveMetadataPath(request.Source);
                var torrent = await Torrent.LoadAsync(path);
                if (_engine.Contains(torrent)) throw new InvalidOperationException("That torrent is already in ATOMIC Downloader.");
                id = torrent.InfoHashes.V1OrV2.ToHex();
                var stored = Path.Combine(_stateDirectory, "torrents", id + ".torrent");
                Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
                File.Copy(path, stored, overwrite: true);
                await AddFromSourceAsync(torrent, stored, directory, id,
                    DateTimeOffset.UtcNow, null, start: true);
            }
            await SaveAsync();
            return Snapshot(Find(id) ?? throw new InvalidOperationException("The torrent could not be added."));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetStateAsync(string id, string action)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Require(id);
            switch (action)
            {
                case "start":
                    await manager.StartAsync();
                    break;
                case "pause":
                    await manager.PauseAsync();
                    break;
                case "stop":
                    await manager.StopAsync();
                    break;
                case "recheck":
                    await manager.StopAsync();
                    await manager.SetNeedsHashCheckAsync();
                    await manager.StartAsync();
                    break;
                default:
                    throw new ArgumentException($"Unknown torrent action '{action}'.");
            }
            _store.SetPaused(id, action != "start" && action != "recheck");
            await SaveAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetAllAsync(string action)
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var manager in _engine.Torrents)
            {
                switch (action)
                {
                    case "start":
                        await manager.StartAsync();
                        break;
                    case "pause":
                        await manager.PauseAsync();
                        break;
                    default:
                        throw new ArgumentException($"Unknown torrent action '{action}'.");
                }
                _store.SetPaused(Identifier(manager), action == "pause");
            }
            await SaveAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string id, bool deleteData)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Require(id);
            await manager.StopAsync();
            await _engine.RemoveAsync(manager, deleteData
                ? RemoveMode.CacheDataAndDownloadedData
                : RemoveMode.KeepAllData);
            _store.Forget(id);
            await SaveAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentDetailsDto?> SetPriorityAsync(string id, FilePriorityRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Require(id);
            var priority = request.Priority.Trim().ToLowerInvariant() switch
            {
                "off" or "donotdownload" => Priority.DoNotDownload,
                "low" => Priority.Low,
                "normal" => Priority.Normal,
                "high" => Priority.High,
                _ => throw new ArgumentException($"Unknown priority '{request.Priority}'.")
            };
            if (request.Index < 0 || request.Index >= manager.Files.Count)
                throw new ArgumentOutOfRangeException(nameof(request.Index));
            await manager.SetFilePriorityAsync(manager.Files[request.Index], priority);
            await SaveAsync();
            return Details(manager);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentDetailsDto?> SetLimitsAsync(string id, TorrentLimitsRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Require(id);
            await manager.UpdateSettingsAsync(new TorrentSettingsBuilder(manager.Settings)
            {
                MaximumDownloadRate = ValidRate(request.DownloadRate),
                MaximumUploadRate = ValidRate(request.UploadRate),
            }.ToSettings());
            await SaveAsync();
            return Details(manager);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentDetailsDto?> AddTrackerAsync(string id, TrackerRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            var manager = Require(id);
            if (!Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https" or "udp"))
                throw new ArgumentException("Enter an http, https or udp tracker URL.");
            await manager.TrackerManager.AddTrackerAsync(uri);
            await SaveAsync();
            return Details(manager);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DownloaderStateDto> UpdatePreferencesAsync(PreferencesRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            _store.UpdatePreferences(preferences =>
            {
                if (request.DownloadDirectory is not null)
                    preferences.DownloadDirectory = ResolveDirectory(request.DownloadDirectory);
                if (request.DownloadLimit is not null) preferences.DownloadLimit = ValidRate(request.DownloadLimit.Value);
                if (request.UploadLimit is not null) preferences.UploadLimit = ValidRate(request.UploadLimit.Value);
                if (request.AllowDht is not null) preferences.AllowDht = request.AllowDht.Value;
                if (request.AllowLocalPeerDiscovery is not null) preferences.AllowLocalPeerDiscovery = request.AllowLocalPeerDiscovery.Value;
                if (request.ListenPort is not null)
                {
                    if (request.ListenPort is < 0 or > 65535) throw new ArgumentException("Port must be 0–65535.");
                    preferences.ListenPort = request.ListenPort.Value;
                }
            });
            await _engine.UpdateSettingsAsync(EngineSettings(_store.Preferences, _stateDirectory));
            await SaveAsync();
            var torrents = SnapshotAll();
            return new DownloaderStateDto(torrents, Stats(torrents), PreferencesDto());
        }
        finally
        {
            _gate.Release();
        }
    }

    private static object LoadRecord(TorrentRecord record) =>
        record.Source.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
            ? Torrent.Load(record.Source)
            : MagnetLink.Parse(record.Source);

    private async Task AddFromSourceAsync(object source, string sourceText, string directory, string id,
        DateTimeOffset addedAt, DateTimeOffset? completedAt, bool start)
    {
        var manager = source switch
        {
            Torrent torrent => await _engine.AddAsync(torrent, directory, ManagerSettings()),
            MagnetLink magnet => await _engine.AddAsync(magnet, directory, ManagerSettings()),
            _ => throw new ArgumentException("Unsupported torrent source.")
        };

        _store.Remember(new TorrentRecord
        {
            Id = id,
            Source = sourceText,
            DownloadDirectory = directory,
            AddedAt = addedAt,
            CompletedAt = completedAt,
        });

        Track(manager, id);
        if (start) await manager.StartAsync();
    }

    private void Track(TorrentManager manager, string id)
    {
        manager.TorrentStateChanged += async (_, args) =>
        {
            if (args.NewState != TorrentState.Seeding) return;

            await _gate.WaitAsync();
            try
            {
                if (_disposed || Find(id) != manager || manager.State != TorrentState.Seeding) return;

                await manager.StopAsync(TimeSpan.FromSeconds(2));
                await _engine.RemoveAsync(manager, RemoveMode.KeepAllData);
                _store.Forget(id);
                await SaveAsync();
                _onDownloadCompleted?.Invoke(manager.Name ?? "Download");
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError("Could not finish completed torrent {0}: {1}", id, exception);
            }
            finally
            {
                _gate.Release();
            }
        };
    }

    private async Task SaveLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(_lifetime.Token);
                await _gate.WaitAsync(_lifetime.Token);
                try { await SaveEngineAsync(); }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception)
            {
                // A transient disk failure must not take the transfers down.
            }
        }
    }

    private async Task SaveAsync()
    {
        await SaveEngineAsync();
    }

    private async Task SaveEngineAsync()
    {
        try
        {
            await _engine.SaveStateAsync(_statePath);
        }
        catch (Exception)
        {
            // The next periodic save retries; the catalogue is already durable.
        }
    }

    private TorrentSettings ManagerSettings() => new TorrentSettingsBuilder
    {
        MaximumDownloadRate = ValidRate(_store.Preferences.DownloadLimit),
        MaximumUploadRate = ValidRate(_store.Preferences.UploadLimit),
        AllowDht = _store.Preferences.AllowDht,
        AllowPeerExchange = true,
        CreateContainingDirectory = true,
    }.ToSettings();

    private static EngineSettings EngineSettings(DownloaderPreferences preferences, string stateDirectory)
    {
        var builder = new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(stateDirectory, "cache"),
            AllowLocalPeerDiscovery = preferences.AllowLocalPeerDiscovery,
            AllowPortForwarding = true,
            AutoSaveLoadDhtCache = true,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            MaximumDownloadRate = ValidRate(preferences.DownloadLimit),
            MaximumUploadRate = ValidRate(preferences.UploadLimit),
            ListenEndPoints = new Dictionary<string, System.Net.IPEndPoint>
            {
                ["ipv4"] = new(System.Net.IPAddress.Any, preferences.ListenPort),
                ["ipv6"] = new(System.Net.IPAddress.IPv6Any, preferences.ListenPort),
            },
        };
        if (!preferences.AllowDht) builder.DhtEndPoint = null;
        return builder.ToSettings();
    }

    private static int ValidRate(long rate) => rate <= 0 ? 0 : (int)Math.Clamp(rate, 1, int.MaxValue);

    private static string PriorityName(Priority priority) => priority switch
    {
        Priority.DoNotDownload => "off",
        Priority.Low => "low",
        Priority.Normal => "normal",
        Priority.High => "high",
        _ => priority.ToString().ToLowerInvariant()
    };

    private static string ResolveDirectory(string? directory)
    {
        var candidate = string.IsNullOrWhiteSpace(directory)
            ? DownloaderStore.DefaultDownloadDirectory()
            : Path.GetFullPath(directory.Trim());
        if (File.Exists(candidate)) throw new ArgumentException("The download location is a file, not a folder.");
        Directory.CreateDirectory(candidate);
        return candidate;
    }

    private static string ResolveMetadataPath(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException("Choose a .torrent file or paste a magnet link.");
        if (!source.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .torrent files are accepted.");
        var path = Path.GetFullPath(source);
        if (!File.Exists(path)) throw new FileNotFoundException("The .torrent file is no longer available.", path);
        if (new FileInfo(path).Length > MaxMetadataBytes) throw new ArgumentException("That .torrent file is too large.");
        return path;
    }

    private TorrentManager? Find(string id) => _engine.Torrents.FirstOrDefault(manager => Identifier(manager) == id);

    private TorrentManager Require(string id) =>
        Find(id) ?? throw new KeyNotFoundException("That transfer is no longer in ATOMIC Downloader.");

    private static string Identifier(TorrentManager manager) => manager.InfoHashes.V1OrV2.ToHex();

    private DownloaderPreferencesDto PreferencesDto() => new(
        _store.Preferences.DownloadDirectory,
        _store.Preferences.DownloadLimit,
        _store.Preferences.UploadLimit,
        _store.Preferences.AllowDht,
        _store.Preferences.AllowLocalPeerDiscovery,
        _store.Preferences.ListenPort);

    private IReadOnlyList<TorrentSummary> SnapshotAll() =>
        _engine.Torrents.Select(Snapshot).ToArray();

    /// <summary>Builds details for a manager while the caller holds <see cref="_gate"/>.</summary>
    private TorrentDetailsDto Details(TorrentManager manager)
    {
        var summary = Snapshot(manager);
        var restoredCompletion = HasRecordedCompletion(manager, summary.CompletedAt);
        var files = manager.HasMetadata
            ? manager.Files.Select((file, index) =>
            {
                var downloaded = restoredCompletion ? file.Length : file.BytesDownloaded();
                return new TorrentFileDto(index, file.Path, file.Length, downloaded,
                    file.Length > 0 ? Math.Clamp(100.0 * downloaded / file.Length, 0, 100) : 0,
                    PriorityName(file.Priority));
            })
            .ToArray()
        : [];

        var trackers = manager.TrackerManager.Tiers
            .SelectMany(tier => tier.Trackers)
            .Select(tracker => new TorrentTrackerDto(
                tracker.Uri.ToString(),
                tracker.Status.ToString(),
                !string.IsNullOrWhiteSpace(tracker.FailureMessage) ? tracker.FailureMessage : tracker.WarningMessage,
                (int)tracker.TimeSinceLastAnnounce.TotalSeconds))
            .ToArray();

        return new TorrentDetailsDto(
            summary, files, trackers,
            manager.Settings.MaximumDownloadRate, manager.Settings.MaximumUploadRate,
            manager.Settings.MaximumConnections);
    }

    private TorrentSummary Snapshot(TorrentManager manager)
    {
        var id = Identifier(manager);
        var record = _store.Find(id);
        var size = manager.Torrent?.Size ?? manager.MagnetLink?.Size ?? 0;
        var progress = HasRecordedCompletion(manager, record?.CompletedAt) ? 100 : Math.Clamp(manager.Progress, 0, 100);
        var downloaded = (long)Math.Round(size * progress / 100.0);
        var rate = manager.Monitor.DownloadRate;
        var trackers = manager.TrackerManager.Tiers
            .SelectMany(tier => tier.Trackers)
            .Select(tracker => tracker.Uri.ToString())
            .Distinct()
            .ToArray();

        return new TorrentSummary(
            id,
            manager.Name,
            size,
            progress,
            manager.State.ToString(),
            rate,
            manager.Monitor.UploadRate,
            downloaded,
            manager.Monitor.DataBytesSent,
            manager.Peers.Seeds,
            manager.Peers.Leechs,
            manager.State == TorrentState.Downloading && rate > 0 && size > downloaded
                ? (size - downloaded) / (double)rate
                : null,
            manager.Error?.Exception?.Message,
            record?.AddedAt ?? DateTimeOffset.UtcNow,
            record?.CompletedAt,
            manager.SavePath ?? record?.DownloadDirectory ?? DownloaderStore.DefaultDownloadDirectory(),
            manager.HasMetadata,
            trackers);
    }

    // A completed manager stays offline on restore, so the engine has yet to load its piece state.
    private static bool HasRecordedCompletion(TorrentManager manager, DateTimeOffset? completedAt) =>
        completedAt is not null && manager.State == TorrentState.Stopped && !manager.HashChecked;

    private DownloaderStatsDto Stats(IReadOnlyList<TorrentSummary> torrents) => new(
        _engine.TotalDownloadRate,
        _engine.TotalUploadRate,
        torrents.Sum(torrent => torrent.Downloaded),
        torrents.Sum(torrent => torrent.Uploaded),
        torrents.Count(torrent => torrent.State is "Downloading" or "Hashing" or "FetchingHashes" or "Starting"),
        torrents.Count(torrent => torrent.State == "Seeding"),
        torrents.Count(torrent => torrent.State is "Paused" or "HashingPaused"),
        torrents.Count);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (_saver is not null)
        {
            try { await _saver; }
            catch (OperationCanceledException) { }
        }
        await _gate.WaitAsync();
        try
        {
            await _engine.StopAllAsync();
            await SaveEngineAsync();
        }
        finally
        {
            _gate.Release();
        }
        _engine.Dispose();
        _lifetime.Dispose();
        // MonoTorrent can deliver queued state changes after the engine is disposed.
        // Leave the managed semaphore available so those callbacks can observe _disposed.
    }
}
