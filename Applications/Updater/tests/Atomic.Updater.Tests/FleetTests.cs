using System.Collections.Concurrent;
using Atomic.Updater;

internal static class FleetTests
{
    public static FleetInventory Inventory { get; } = new(Path.Combine(Path.GetTempPath(), $"atomic-fleet-test-{Guid.NewGuid():N}"));

    public static async Task CheckBackend()
    {
        var computers = FleetInventory.Parse("# Home\nalpha\nmichael@beta\n192.0.2.15\n2001:db8::5\n");
        Assert(computers.Length == 4 && computers[1].User == "michael", "Inventory accepts SSH aliases, usernames and IP addresses.");
        foreach (var invalid in new[] { "-oFake=yes", "alpha;command", "alpha\nALPHA.", "localhost", "127.0.0.1", FleetComputer.Local.Host })
        {
            try { _ = FleetInventory.Parse(invalid); throw new InvalidOperationException($"Expected rejection: {invalid}"); }
            catch (FormatException) { }
        }
        Inventory.Save("alpha\n# Comment\nmichael@beta\n");
        Assert(FleetInventory.Parse(Inventory.Read()).Select(computer => computer.Endpoint).SequenceEqual(["alpha", "michael@beta"]),
            "Inventory round-trips through disk.");

        var backend = new FakeFleetBackend();
        var batch = new FleetBatch(backend);
        var results = new Dictionary<string, FleetResult>();
        await batch.Run(FleetAction.UpdateAndRestart,
            [FleetComputer.Local, new("failed"), new("unconfirmed"), new("alpha"), new("restart-failed")],
            (_, _) => { }, (computer, result) => results.Add(computer.Host, result));
        Assert(backend.Calls.SequenceEqual(["install:failed", "install:unconfirmed", "install:alpha", "restart:alpha", "status:alpha",
            "install:restart-failed", "restart:restart-failed", $"install:{FleetComputer.Local.Host}", $"restart:{FleetComputer.Local.Host}"]),
            "A batch skips restarts after failed or unconfirmed updates, continues to other hosts, and requests the management restart last.");
        Assert(results["failed"].Outcome == FleetOutcome.Failed && results["unconfirmed"].Outcome == FleetOutcome.Unconfirmed &&
            results["restart-failed"].Summary == "Updates completed · Restart failed", "Update and restart outcomes stay distinct per host.");

        await CheckParallelOperations();

        const string snapshot = """
            BOOT	6344e2d5-1111-4555-9555-555555555555
            CONNECTION	192.0.2.1 1145 192.0.2.15 22
            OS	Fedora Linux 45 (Workstation Edition)
            ATOMIC	202612300309.6846906-1.fc45
            DISK	/	2048	1024	50%
            MEM	8000	2300
            SUDO_DNF	yes
            SUDO_RESTART	no
            """;
        var parsed = FedoraFleet.ParseStatus(new(0, snapshot, ""), false);
        Assert(parsed.SshVerified && parsed.Addresses.SequenceEqual(["192.0.2.15"]) &&
            parsed is { SudoUpdate: true, SudoRestart: false, Memory.AvailableKiB: 2300 } && parsed.Disks?.Single().AvailableKiB == 1024,
            "Status separates DNF and reboot sudo and shows resources and the connected address.");
        var unreachable = FedoraFleet.ParseStatus(new(255, "", "debug1: Connecting to alpha [192.0.2.15] port 22.\nssh: connect to host alpha port 22: Connection refused"), false);
        Assert(!unreachable.SshVerified && unreachable.Network.Contains("refused") && unreachable.Addresses.SequenceEqual(["192.0.2.15"]),
            "An SSH refusal retains the IP without claiming SSH was authenticated.");
        var denied = FedoraFleet.ParseStatus(new(255, "", "debug1: Connection established.\nHost key verification failed."), false);
        Assert(!denied.SshVerified && denied.Network == "SSH reachable" && denied.Detail == "Host key verification failed.",
            "Transport reachability is reported separately from host authentication.");

        IReadOnlyList<string> arguments = [];
        var response = new FleetProcessResult(100, "sample package", "");
        var fedora = new FedoraFleet((path, args, _) =>
        {
            Assert(path == "/usr/bin/ssh", "Remote operations use SSH without a local shell.");
            arguments = args;
            return Task.FromResult(response);
        }, () => Task.CompletedTask);
        var offered = await fedora.CheckUpdates(computers[1]);
        Assert(offered is { Outcome: FleetOutcome.Succeeded, Summary: "RPM updates available" } &&
            arguments.Contains("BatchMode=yes") && arguments.Contains("StrictHostKeyChecking=yes") && arguments.Contains("UpdateHostKeys=no") &&
            arguments.Contains("michael") && arguments.Contains("beta"), "DNF exit 100 reports available updates via non-interactive, trusted SSH.");
        response = new(1, "", "Repository unavailable");
        Assert((await fedora.CheckUpdates(computers[1])).Outcome == FleetOutcome.Failed, "DNF errors never look up to date.");
        response = new(255, "", "SSH connection lost");
        Assert((await fedora.Install(computers[1])).Outcome == FleetOutcome.Unconfirmed && arguments[^1].Contains("/system-update") &&
            arguments[^1].Contains(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()),
            "An interrupted SSH update is unconfirmed, and the command guards against offline updates and management aliases.");
        response = new(0, snapshot + "\nCPU\t44\t2\t33\t500\t12\t3\t7\t0\nGPU\tRadeon\t0\nGPU\tIntel\t\nGPU\tOther\t105", "");
        var metrics = await fedora.ReadMetrics(computers[1]);
        Assert(metrics is { Cpu: { Total: 601, Idle: 512 }, Memory.AvailableKiB: 2300 } && metrics.Disks.Length == 1 &&
            metrics.Gpus.Select(device => device.Percent).SequenceEqual(new int?[] { 0, null, null }),
            "Telemetry distinguishes zero utilisation from unavailable and invalid readings.");
        Assert(metrics.Cpu!.UsageSince(new(501, 452)) is { } fraction && Math.Abs(fraction - 0.4) < 1e-9 &&
            metrics.Cpu.UsageSince(new(800, 700)) is null, "CPU uses interval deltas, rejecting counter resets.");
        Assert(!arguments[^1].Contains("sudo") && !arguments[^1].Contains("dnf"), "Resource probes do not use elevated permissions or check repositories.");
        Assert(arguments[^1].Contains("df -Pk / /home /var ") && !arguments[^1].Contains(" /boot "),
            "Fleet measures root, home and var without checking the boot filesystem.");
        Console.WriteLine("Passed: Fleet inventory, command handling, status and telemetry parsing, and batch safeguards.");
    }

    private static async Task CheckParallelOperations()
    {
        FleetComputer[] remotes = [new("fast"), new("slow")];
        var local = FleetComputer.Local;
        FleetComputer[] computers = [local, .. remotes];
        var timeout = TimeSpan.FromSeconds(5);
        foreach (var action in new[] { FleetAction.Update, FleetAction.UpdateAndRestart, FleetAction.Restart })
        {
            var installs = computers.ToDictionary(computer => computer, _ => PendingResult());
            var reboots = computers.ToDictionary(computer => computer, _ => PendingResult());
            var restartStarted = computers.ToDictionary(computer => computer, _ => PendingSignal());
            var localWaiting = PendingSignal();
            var completed = computers.ToDictionary(computer => computer, _ => PendingResult());
            var backend = new FakeFleetBackend
            {
                InstallOverride = computer => installs[computer].Task,
                RestartOverride = computer =>
                {
                    restartStarted[computer].TrySetResult();
                    return reboots[computer].Task;
                },
            };
            var running = new FleetBatch(backend).Run(action, computers, (computer, status) =>
            {
                if (computer.IsLocal && status.StartsWith("Waiting for remote computers", StringComparison.Ordinal))
                    localWaiting.TrySetResult();
            }, (computer, result) => completed[computer].SetResult(result));
            if (action == FleetAction.Restart)
            {
                Assert(remotes.All(remote => restartStarted[remote].Task.IsCompleted) && !restartStarted[local].Task.IsCompleted,
                    "Standalone restart starts every remote together, leaving the management computer up to monitor them.");
                await localWaiting.Task.WaitAsync(timeout);
            }
            else
            {
                Assert(backend.Calls.Order().SequenceEqual(computers.Select(computer => $"install:{computer.Host}").Order()),
                    "Every selected install starts before any install finishes, including the management computer.");
                installs[local].SetResult(new(FleetOutcome.Succeeded, "Updates completed"));
                if (action == FleetAction.Update)
                    await completed[local].Task.WaitAsync(timeout);
                else
                    await localWaiting.Task.WaitAsync(timeout);
                installs[remotes[0]].SetResult(new(FleetOutcome.Succeeded, "Updates completed"));
                if (action == FleetAction.UpdateAndRestart)
                    await restartStarted[remotes[0]].Task.WaitAsync(timeout);
                Assert(!completed[remotes[1]].Task.IsCompleted && !restartStarted[local].Task.IsCompleted,
                    "A fast remote does not wait for a slow update, and the management computer has not restarted.");
                installs[remotes[1]].SetResult(new(FleetOutcome.Failed, "Update failed"));
            }

            if (action != FleetAction.Update)
            {
                reboots[remotes[0]].SetResult(new(FleetOutcome.Succeeded, "Restarted"));
                if (action == FleetAction.Restart)
                {
                    await completed[remotes[0]].Task.WaitAsync(timeout);
                    Assert(!restartStarted[local].Task.IsCompleted, "The management restart waits while any remote restart is pending.");
                    reboots[remotes[1]].SetResult(new(FleetOutcome.Unconfirmed, "Restart not confirmed"));
                }
                await restartStarted[local].Task.WaitAsync(timeout);
                Assert(remotes.All(remote => completed[remote].Task.IsCompleted), "The management restart starts only after the remotes settle.");
                reboots[local].SetResult(new(FleetOutcome.Succeeded, "Restart requested"));
            }
            await running.WaitAsync(timeout);
            if (action != FleetAction.Restart)
                Assert((await completed[remotes[1]].Task).Outcome == FleetOutcome.Failed && !restartStarted[remotes[1]].Task.IsCompleted,
                    "A failed update is not followed by a restart and does not block other computers.");
        }

        static TaskCompletionSource PendingSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        static TaskCompletionSource<FleetResult> PendingResult() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static async Task<int> CheckReal(string[] hosts)
    {
        var fedora = new FedoraFleet(FleetProcess.Run, () => throw new InvalidOperationException("This test must not restart anything."));
        var computers = FleetInventory.Parse(string.Join('\n', hosts)).Prepend(FleetComputer.Local);
        var passed = await Task.WhenAll(computers.Select(async computer =>
        {
            var report = await fedora.Inspect(computer);
            var first = await fedora.ReadMetrics(computer);
            var updates = await fedora.CheckUpdates(computer);
            var second = await fedora.ReadMetrics(computer);
            var cpu = first.Cpu is { } old ? second.Cpu?.UsageSince(old) : null;
            var gpu = string.Join(", ", second.Gpus.Select(device => $"{device.Name}: {(device.Percent is { } load ? $"{load}%" : "unavailable")}"));
            Console.WriteLine($"{computer.Endpoint}: {report.Network}, {string.Join(", ", report.Addresses)}; SSH: {(computer.IsLocal ? "n/a" : report.SshVerified)}; " +
                $"sudo DNF/restart: {report.SudoUpdate}/{report.SudoRestart}; {report.OperatingSystem}; ATOMIC {report.AtomicVersion}; " +
                $"CPU {cpu:P0}; GPU {gpu}; memory available {second.Memory?.AvailableKiB / 1024} MiB; {second.Disks.Length} filesystems; {updates.Summary}.");
            if (updates.Outcome == FleetOutcome.Failed) Console.Error.WriteLine(updates.Detail);
            return (computer.IsLocal || report.SshVerified) && report.SudoUpdate == true && (computer.IsLocal || report.SudoRestart == true) &&
                report.OperatingSystem is not null && cpu is not null && second.Memory is not null && second.Disks.Length > 0 && updates.Outcome == FleetOutcome.Succeeded;
        }));
        return passed.All(ok => ok) ? 0 : 1;
    }

    private static void Assert(bool predicate, string message)
    {
        if (!predicate) throw new InvalidOperationException(message);
    }
}

internal sealed class FakeFleetBackend : IFleetBackend
{
    public ConcurrentQueue<string> Calls { get; } = new();
    public bool OfflinePrepared { get; set; }
    public HashSet<string> NeedsUpdates { get; } = [];
    public Dictionary<string, string> AtomicVersions { get; } = [];
    public Dictionary<FleetComputer, int> SampleCounts { get; } = [];
    public Func<FleetComputer, Task<FleetStatus>?>? InspectOverride { get; init; }
    public Func<FleetComputer, Task<FleetResult>>? InstallOverride { get; init; }
    public Func<FleetComputer, Task<FleetResult>>? RestartOverride { get; init; }

    public Task<FleetStatus> Inspect(FleetComputer computer)
    {
        Calls.Enqueue($"status:{computer.Host}");
        return InspectOverride?.Invoke(computer) ?? Task.FromResult(new FleetStatus("SSH reachable", ["192.0.2.15"], !computer.IsLocal, true, !computer.IsLocal && computer.Host != "alpha",
            "Fedora Linux 45", AtomicVersions.GetValueOrDefault(computer.Host, "test-version"),
            [new("/", 4000, 2000, "50%")], new(8000, 3000)));
    }

    public Task<FleetMetrics> ReadMetrics(FleetComputer computer)
    {
        if (computer.Host == "beta") throw new IOException("Connection timed out");
        var count = SampleCounts[computer] = SampleCounts.GetValueOrDefault(computer) + 1;
        return Task.FromResult(new FleetMetrics(Guid.Empty, [new("/", 4000, 2000, "50%"), new("/var", 800, 80, "90%")],
            new(8000, 4000), new((ulong)count * 100, (ulong)count * 65), [new("AMD", 25), new("Intel", null)]));
    }

    public Task<FleetResult> CheckUpdates(FleetComputer computer)
    {
        Calls.Enqueue($"check:{computer.Host}");
        if (computer.IsLocal && OfflinePrepared)
            return Task.FromResult(new FleetResult(FleetOutcome.Succeeded, "Restart to install", UpdatesAvailable: true, RestartToInstall: true));
        var pending = NeedsUpdates.Contains(computer.Host);
        return Task.FromResult(new FleetResult(FleetOutcome.Succeeded, pending ? "RPM updates available" : "RPMs are up to date", UpdatesAvailable: pending));
    }

    public Task<FleetResult> Install(FleetComputer computer)
    {
        Calls.Enqueue($"install:{computer.Host}");
        if (InstallOverride is { } install) return install(computer);
        NeedsUpdates.Remove(computer.Host);
        return Task.FromResult(computer.Host switch
        {
            "failed" => new FleetResult(FleetOutcome.Failed, "Update failed"),
            "unconfirmed" => new(FleetOutcome.Unconfirmed, "Update not confirmed"),
            _ => new(FleetOutcome.Succeeded, "Update completed"),
        });
    }

    public Task<FleetResult> Restart(FleetComputer computer, Action<string> progress)
    {
        Calls.Enqueue($"restart:{computer.Host}");
        return RestartOverride?.Invoke(computer) ?? Task.FromResult(computer.Host == "restart-failed" ? new FleetResult(FleetOutcome.Failed, "Restart failed")
            : new(FleetOutcome.Succeeded, "Restart requested"));
    }
}
