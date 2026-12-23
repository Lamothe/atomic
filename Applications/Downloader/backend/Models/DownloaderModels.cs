namespace Atomic.Downloader.Models;

/// <summary>A compact torrent row for the transfer list.</summary>
public sealed record TorrentSummary(
    string Id,
    string? Name,
    long Size,
    double Progress,
    string State,
    long DownloadRate,
    long UploadRate,
    long Downloaded,
    long Uploaded,
    int Seeds,
    int Peers,
    double? EtaSeconds,
    string? Error,
    DateTimeOffset AddedAt,
    DateTimeOffset? CompletedAt,
    string DownloadDirectory,
    bool HasMetadata,
    IReadOnlyList<string> Trackers);

public sealed record TorrentFileDto(
    int Index,
    string Path,
    long Length,
    long Downloaded,
    double Progress,
    string Priority);

public sealed record TorrentTrackerDto(
    string Uri,
    string Status,
    string? Message,
    int SecondsSinceAnnounce);

public sealed record TorrentDetailsDto(
    TorrentSummary Summary,
    IReadOnlyList<TorrentFileDto> Files,
    IReadOnlyList<TorrentTrackerDto> Trackers,
    long DownloadLimit,
    long UploadLimit,
    int MaximumConnections);

public sealed record DownloaderPreferencesDto(
    string DownloadDirectory,
    long DownloadLimit,
    long UploadLimit,
    bool AllowDht,
    bool AllowLocalPeerDiscovery,
    int ListenPort);

public sealed record DownloaderStatsDto(
    long DownloadRate,
    long UploadRate,
    long Downloaded,
    long Uploaded,
    int Downloading,
    int Seeding,
    int Paused,
    int Total);

public sealed record DownloaderStateDto(
    IReadOnlyList<TorrentSummary> Torrents,
    DownloaderStatsDto Stats,
    DownloaderPreferencesDto Preferences);

public sealed record AddTorrentRequest(string Source, string? DownloadDirectory);

public sealed record TorrentLimitsRequest(long DownloadRate, long UploadRate);

public sealed record FilePriorityRequest(int Index, string Priority);

public sealed record TrackerRequest(string Uri);

public sealed record PreferencesRequest(
    string? DownloadDirectory,
    long? DownloadLimit,
    long? UploadLimit,
    bool? AllowDht,
    bool? AllowLocalPeerDiscovery,
    int? ListenPort);
