using Atomic.Downloader.Models;
using Atomic.Downloader.Services;
using MonoTorrent;
using Xunit;

namespace Atomic.Downloader.Tests;

public class EngineTests
{
    [Fact]
    public void Store_RoundTripsPreferencesAndRecords()
    {
        var directory = Directory.CreateTempSubdirectory("downloader-store-").FullName;
        try
        {
            var store = new DownloaderStore(directory);
            store.UpdatePreferences(preferences =>
            {
                preferences.DownloadLimit = 512;
                preferences.AllowDht = false;
                preferences.DownloadDirectory = Path.Combine(directory, "downloads");
            });
            store.Remember(new TorrentRecord { Id = "ABC", Source = "magnet:?xt=urn:btih:ABC", DownloadDirectory = "downloads" });

            var reloaded = new DownloaderStore(directory);
            Assert.Equal(512, reloaded.Preferences.DownloadLimit);
            Assert.False(reloaded.Preferences.AllowDht);
            Assert.Equal(Path.Combine(directory, "downloads"), reloaded.Preferences.DownloadDirectory);
            Assert.Equal("ABC", Assert.Single(reloaded.Records).Id);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Add_RemovesACompletedLocalTorrentAndKeepsItsFiles()
    {
        var (directory, metadata, payload) = await Fixture();
        var completions = new List<string>();
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"), completions.Add);

        var summary = await service.AddAsync(new AddTorrentRequest(metadata, payload));
        Assert.True(await WaitForRemoval(service, summary.Id));
        Assert.Equal(summary.Name, Assert.Single(completions));
        Assert.Empty(summary.Trackers);

        Assert.Null(await service.GetDetailsAsync(summary.Id));
        Assert.Empty((await service.GetStateAsync()).Torrents);
        Assert.Equal(20000, new FileInfo(Path.Combine(payload, "note.txt")).Length);
    }

    [Fact]
    public async Task Add_RejectsTheSameTorrentTwice()
    {
        var (directory, metadata, _) = await Fixture();
        var payload = Path.Combine(directory, "incomplete");
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"));
        await service.AddAsync(new AddTorrentRequest(metadata, payload));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AddAsync(new AddTorrentRequest(metadata, payload)));
    }

    [Fact]
    public async Task Remove_CanKeepOrDeleteThePayload()
    {
        var (directory, metadata, payload) = await Fixture();
        var file = Path.Combine(payload, "note.txt");
        await File.WriteAllTextAsync(file, new string('x', 20000));
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"));

        var first = await service.AddAsync(new AddTorrentRequest(metadata, payload));
        await service.RemoveAsync(first.Id, deleteData: false);
        Assert.True(File.Exists(file));

        var second = await service.AddAsync(new AddTorrentRequest(metadata, payload));
        await service.RemoveAsync(second.Id, deleteData: true);
        Assert.False(File.Exists(file));
        Assert.Empty((await service.GetStateAsync()).Torrents);
    }

    [Fact]
    public async Task Details_MutationsReturnUpdatedDetails()
    {
        var (directory, metadata, _) = await Fixture();
        var payload = Path.Combine(directory, "incomplete");
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"));
        var added = await service.AddAsync(new AddTorrentRequest(metadata, payload));

        static async Task<T> WithTimeout<T>(Task<T> task) =>
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))) == task
                ? await task
                : throw new TimeoutException("A details mutation deadlocked.");

        var off = await WithTimeout(service.SetPriorityAsync(added.Id, new FilePriorityRequest(0, "off")));
        Assert.Equal("off", off!.Files[0].Priority);

        var priority = await WithTimeout(service.SetPriorityAsync(added.Id, new FilePriorityRequest(0, "High")));
        Assert.Equal("high", priority!.Files[0].Priority);

        var limits = await WithTimeout(service.SetLimitsAsync(added.Id, new TorrentLimitsRequest(128, 64)));
        Assert.Equal(128, limits!.DownloadLimit);
        Assert.Equal(64, limits.UploadLimit);

        var trackers = await WithTimeout(service.AddTrackerAsync(added.Id, new TrackerRequest("udp://tracker.example:6969/announce")));
        Assert.Contains(trackers!.Trackers, tracker => tracker.Uri.Contains("tracker.example"));
    }

    [Fact]
    public async Task Preferences_UpdateGlobalLimits()
    {
        var (directory, _, _) = await Fixture();
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"));
        var state = await service.UpdatePreferencesAsync(new PreferencesRequest(null, 256, 128, false, false, 0));
        Assert.Equal(256, state.Preferences.DownloadLimit);
        Assert.Equal(128, state.Preferences.UploadLimit);
        Assert.False(state.Preferences.AllowDht);
    }

    [Fact]
    public async Task CompletedTransfer_StaysRemovedAfterRestart()
    {
        var (directory, metadata, payload) = await Fixture();
        var stateDirectory = Path.Combine(directory, "state");
        var first = await TorrentEngineService.CreateAsync(stateDirectory);
        var added = await first.AddAsync(new AddTorrentRequest(metadata, payload));
        Assert.True(await WaitForRemoval(first, added.Id));
        await first.DisposeAsync();

        await using var second = await TorrentEngineService.CreateAsync(stateDirectory);
        Assert.Empty((await second.GetStateAsync()).Torrents);
        Assert.True(File.Exists(Path.Combine(payload, "note.txt")));
    }

    [Fact]
    public async Task Startup_RemovesPreviouslyCompletedTransferAndKeepsItsFiles()
    {
        var (directory, metadata, payload) = await Fixture();
        var stateDirectory = Path.Combine(directory, "state");
        var first = await TorrentEngineService.CreateAsync(stateDirectory);
        var file = Path.Combine(payload, "note.txt");
        var contents = await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, new string('x', contents.Length));
        var added = await first.AddAsync(new AddTorrentRequest(metadata, payload));
        await first.DisposeAsync();
        await File.WriteAllTextAsync(file, contents);

        var store = new DownloaderStore(stateDirectory);
        Assert.Single(store.Records).CompletedAt = DateTimeOffset.UtcNow;
        store.SetPaused(added.Id, false);

        var completions = new List<string>();
        await using var second = await TorrentEngineService.CreateAsync(stateDirectory, completions.Add);
        Assert.Empty((await second.GetStateAsync()).Torrents);
        Assert.Empty(new DownloaderStore(stateDirectory).Records);
        Assert.Empty(completions);
        Assert.Equal(contents, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task PausedTransfer_StaysStoppedAfterRestart()
    {
        var (directory, metadata, _) = await Fixture();
        var payload = Path.Combine(directory, "incomplete");
        var stateDirectory = Path.Combine(directory, "state");
        var first = await TorrentEngineService.CreateAsync(stateDirectory);
        var added = await first.AddAsync(new AddTorrentRequest(metadata, payload));
        await first.SetStateAsync(added.Id, "pause");
        await first.DisposeAsync();

        await using var second = await TorrentEngineService.CreateAsync(stateDirectory);
        var restored = Assert.Single((await second.GetStateAsync()).Torrents);
        Assert.Contains(restored.State, new[] { "Stopped", "Paused", "HashingPaused" });
    }

    [Fact]
    public async Task Add_UsesConfiguredDownloadDirectory()
    {
        var (directory, metadata, _) = await Fixture();
        var download = Path.Combine(directory, "chosen-downloads");
        await using var service = await TorrentEngineService.CreateAsync(Path.Combine(directory, "state"));
        await service.UpdatePreferencesAsync(new PreferencesRequest(download, null, null, null, null, null));
        var added = await service.AddAsync(new AddTorrentRequest(metadata, null));
        Assert.Equal(download, added.DownloadDirectory);
    }

    private static async Task<bool> WaitForRemoval(TorrentEngineService service, string id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var state = await service.GetStateAsync();
            if (state.Torrents.All(item => item.Id != id)) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static async Task<(string Directory, string Metadata, string Payload)> Fixture()
    {
        var directory = Directory.CreateTempSubdirectory("downloader-engine-").FullName;
        var payload = Path.Combine(directory, "payload");
        Directory.CreateDirectory(payload);
        await File.WriteAllTextAsync(Path.Combine(payload, "note.txt"), string.Concat(Enumerable.Repeat("Local test payload. ", 1000)));

        var metadata = Path.Combine(directory, "sample.torrent");
        await new TorrentCreator().CreateAsync(new TorrentFileSource(payload), metadata);
        return (directory, metadata, payload);
    }
}
