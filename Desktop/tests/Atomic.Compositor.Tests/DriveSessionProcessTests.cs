using Xunit;

namespace Atomic.Desktop.Compositor.Tests;

public sealed class DriveSessionProcessTests
{
    [Fact]
    public void RequiresACompletedRpmReleaseThatStillMatchesTheInstalledPointer()
    {
        using var fixture = new Fixture();
        const string first = "atomic-desktop-1-1.fc45";
        const string next = "atomic-desktop-2-1.fc45";
        var worker = fixture.PutWorker(first);
        fixture.SetCurrent(first);
        Assert.Null(DriveSessionProcess.InstalledWorker(fixture.Root));

        fixture.SetMarker(first);
        Assert.Equal(worker, DriveSessionProcess.InstalledWorker(fixture.Root));
        fixture.SetCurrent(next);
        Assert.Null(DriveSessionProcess.InstalledWorker(fixture.Root));
        var successor = fixture.PutWorker(next);
        Assert.Null(DriveSessionProcess.InstalledWorker(fixture.Root));
        fixture.SetMarker(next);
        Assert.Equal(successor, DriveSessionProcess.InstalledWorker(fixture.Root));

        fixture.SetMarker("atomic-desktop-1/../../unexpected");
        Assert.Null(DriveSessionProcess.InstalledWorker(fixture.Root));
    }

    [Fact]
    public async Task KeepsTheOldWorkerUntilItsTransferFinishesThenStartsOnlyTheLatestRelease()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        const string first = "atomic-desktop-1-1.fc45";
        const string next = "atomic-desktop-2-1.fc45";
        const string latest = "atomic-desktop-3-1.fc45";
        foreach (var release in new[] { first, next, latest })
        {
            var worker = fixture.PutWorker(release);
            File.WriteAllText(worker, $"""
                #!/bin/sh
                printf '%s\n' '{release}: started' >> '{fixture.Log}'
                if IFS= read -r cmd && [ "$cmd" = reload ]; then
                    printf '%s\n' '{release}: draining' >> '{fixture.Log}'
                    while [ ! -e '{fixture.Finish}' ]; do sleep 0.02; done
                fi
                printf '%s\n' '{release}: exited' >> '{fixture.Log}'
                """ + "\n");
            File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        fixture.SetCurrent(first);
        fixture.SetMarker(first);
        using (var session = new DriveSessionProcess(() => DriveSessionProcess.InstalledWorker(fixture.Root), TimeSpan.FromMilliseconds(20)))
        {
            await fixture.WaitForAsync(first + ": started");
            fixture.SetCurrent(next);
            await Task.Delay(90);
            Assert.Equal(new[] { first + ": started" }, fixture.Lines());
            fixture.SetMarker(next);
            await fixture.WaitForAsync(first + ": draining");
            fixture.SetCurrent(latest);
            fixture.SetMarker(latest);
            Assert.Equal(new[] { first + ": started", first + ": draining" }, fixture.Lines());
            File.WriteAllText(fixture.Finish, "");
            await fixture.WaitForAsync(latest + ": started");
            Assert.Equal(new[] { first + ": started", first + ": draining", first + ": exited", latest + ": started" }, fixture.Lines());
        }
        Assert.Equal(latest + ": exited", fixture.Lines().Last());
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("atomic-drive-session-").FullName;
        public string Log => Path.Combine(Root, "worker.log");
        public string Finish => Path.Combine(Root, "transfer-finished");

        public string PutWorker(string name)
        {
            var directory = Path.Combine(Root, "releases", name, "session", "drive");
            Directory.CreateDirectory(directory);
            var worker = Path.Combine(directory, "Atomic.Drive.Service");
            File.WriteAllText(worker, "");
            return worker;
        }

        public void SetCurrent(string name)
        {
            var current = Path.Combine(Root, "current");
            if (new DirectoryInfo(current).LinkTarget is not null)
                File.Delete(current);
            Directory.CreateSymbolicLink(current, "releases/" + name);
        }

        public void SetMarker(string name) => File.WriteAllText(Path.Combine(Root, "drive-release"), name + "\n");

        public string[] Lines() => File.Exists(Log) ? File.ReadAllLines(Log) : [];

        public async Task WaitForAsync(string line)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!Lines().Contains(line))
                await Task.Delay(20, timeout.Token);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
