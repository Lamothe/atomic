using System.Collections.Concurrent;
using Atomic.Manager;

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

        var config = Directory.CreateTempSubdirectory("atomic-manager-inventory-");
        try
        {
            var oldPath = Path.Combine(config.FullName, "atomic-updater", "computers");
            var newPath = Path.Combine(config.FullName, "atomic-manager", "computers");
            new FleetInventory(oldPath).Save("alpha");
            var managerInventory = new FleetInventory(newPath, oldPath);
            Assert(managerInventory.Read() == "alpha\n", "The previous inventory is read before the new file is created.");
            managerInventory.Save("");
            Assert(FleetInventory.Parse(managerInventory.Read()).Length == 0 && File.ReadAllText(oldPath) == "alpha\n",
                "Clearing the new inventory does not bring back the old entries or change the old file.");
        }
        finally { config.Delete(recursive: true); }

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
        await CheckNightlySchedule();
        await CheckPackageManagement(computers[1]);
        const string largeOutput = "BEGIN { for (i = 0; i < 40000; i++) printf \"x\" }";
        var captured = await FleetProcess.Run("/usr/bin/awk", [largeOutput], TimeSpan.FromSeconds(5), structuredOutput: true);
        var logTail = await FleetProcess.Run("/usr/bin/awk", [largeOutput], TimeSpan.FromSeconds(5));
        Assert(captured is { Output.Length: 40000, OutputTruncated: false } && logTail.OutputTruncated,
            "Package checks retain large structured lists without increasing the transaction log limit.");

        const string snapshot = """
            BOOT	6344e2d5-1111-4555-9555-555555555555
            CONNECTION	192.0.2.1 1145 192.0.2.15 22
            OS	Fedora Linux 45 (Workstation Edition)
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
        const string updatesJson = """
            {
                "upgrades": [
                    {"name":"atomic-desktop","arch":"x86_64","evr":"2-1","repository":"atomic-desktop"},
                    {"name":"systemd","arch":"x86_64","evr":"1:258-4.fc45","repository":"updates"}
                ],
                "obsoleting_packages": [
                    {"name":"atomic-desktop","arch":"x86_64","evr":"2-1","repository":"atomic-desktop",
                     "obsoletes":[{"name":"atomic-old","arch":"x86_64","evr":"1-1","repository":""}]},
                    {"name":"atomic-browser","arch":"x86_64","evr":"2-1","repository":"atomic-desktop"}
                ]
            }
            """;
        var response = new FleetProcessResult(0, updatesJson, "");
        var capturedStructuredOutput = false;
        var fedora = new FedoraFleet((path, args, _, structuredOutput) =>
        {
            Assert(path == "/usr/bin/ssh", "Remote operations use SSH without a local shell.");
            arguments = args;
            capturedStructuredOutput = structuredOutput;
            return Task.FromResult(response);
        }, () => Task.CompletedTask);
        var offered = await fedora.CheckUpdates(computers[1]);
        Assert(offered is { Outcome: FleetOutcome.Succeeded, PendingPackages.Length: 3 } && capturedStructuredOutput &&
            arguments[^1].Contains("check-upgrade --json") &&
            arguments.Contains("BatchMode=yes") && arguments.Contains("StrictHostKeyChecking=yes") && arguments.Contains("UpdateHostKeys=no") &&
            arguments.Contains("michael") && arguments.Contains("beta"), "DNF JSON can contain available updates with exit 0 and uses non-interactive, trusted SSH.");
        Assert(offered.PendingPackages!.Count(entry => entry.IsAtomic) == 2 &&
            offered.PendingPackages!.Single(row => row.Package.Name == "atomic-desktop").Replaces.Single().Name == "atomic-old",
            "Duplicate RPM offers are counted once and keep their replacement information.");
        response = new(100, updatesJson, "");
        Assert((await fedora.CheckUpdates(computers[1])).PendingPackages is { Length: 3 }, "Exit 100 with JSON is accepted as well.");
        response = new(0, "{}", "");
        Assert((await fedora.CheckUpdates(computers[1])).PendingPackages is { Length: 0 }, "An empty DNF result is up to date.");
        foreach (var invalid in new FleetProcessResult[] { new(0, "{", ""), new(0, "{}", "", OutputTruncated: true),
                     new(0, "{\"unexpected\":[]}", ""), new(100, "{}", "") })
        {
            response = invalid;
            Assert(await fedora.CheckUpdates(computers[1]) is { Outcome: FleetOutcome.Failed, PendingPackages: null },
                "Malformed, truncated or inconsistent output must not show as up to date.");
        }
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

    private static async Task CheckNightlySchedule()
    {
        var tmp = Directory.CreateTempSubdirectory("atomic-manager-nightly-");
        try
        {
            var setting = Path.Combine(tmp.FullName, "enabled");
            var state = Path.Combine(tmp.FullName, "runs");
            var runs = 0;
            NightlySchedule Create() => new(setting, state, log => { runs++; log("Test run"); return Task.CompletedTask; });
            var scheduler = Create();
            var first = new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.FromHours(11));
            await scheduler.Tick(first);
            Assert(runs == 0, "Nightly changes require explicit opt-in.");
            File.WriteAllText(setting, "enabled");
            await scheduler.Tick(first.AddMinutes(-1));
            await scheduler.Tick(first.AddMinutes(5));
            Assert(runs == 0, "Nightly runs do not start early or catch up after waking too late.");
            await scheduler.Tick(first);
            await scheduler.Tick(first.AddMinutes(1));
            await Create().Tick(first.AddMinutes(2));
            Assert(runs == 1 && File.ReadAllText(Path.Combine(state, "2027-01-02.log")).Contains("Test run"),
                "The durable run claim prevents duplicates even after restarting Manager.");
            await scheduler.Tick(first.AddDays(1));
            Assert(runs == 2, "A new local day can run once again.");
        }
        finally { tmp.Delete(recursive: true); }

        var response = new FleetProcessResult(1, "[{\"type\":\"reboot\",\"reboot_required\":true}]", "");
        string command = "";
        var fedora = new FedoraFleet((_, args, _, _) => { command = args[^1]; return Task.FromResult(response); }, () => Task.CompletedTask);
        var local = FleetComputer.Local;
        Assert(await fedora.NeedsRestart(local) && command.Contains("needs-restarting --json"), "A valid DNF recommendation permits restart.");
        response = new(0, "[{\"type\":\"reboot\",\"reboot_required\":false}]", "");
        Assert(!await fedora.NeedsRestart(local), "DNF can explicitly say no restart is required.");
        response = new(1, "invalid report", "");
        try { _ = await fedora.NeedsRestart(local); throw new Exception("An invalid report must not allow a restart."); }
        catch (IOException) { }
        response = new(56, "", "Old cron job");
        Assert((await fedora.InstallScheduled(local)).Summary.Contains("old cron job") &&
            command.IndexOf("daily-system-updates", StringComparison.Ordinal) < command.IndexOf(" upgrade", StringComparison.Ordinal),
            "The legacy cron guard runs before a scheduled package update.");
        await fedora.Install(local);
        Assert(!command.Contains("daily-system-updates"), "The legacy guard does not block manual updates.");
    }

    private static async Task CheckPackageManagement(FleetComputer computer)
    {
        const string list = """
            {
                "installed_packages":[{"name":"bash","evr":"5.3-1","arch":"x86_64","repository":"fedora"}],
                "available_packages":[{"name":"bash","evr":"5.4-1","arch":"x86_64","repository":"updates"},
                    {"name":"bash-devel","evr":"5.3-1","arch":"x86_64","repository":"updates"}]
            }
            """;
        const string transaction = """
            {"rpms":[
                {"nevra":"bash-devel-5.3-1.x86_64","action":"Install","reason":"User","repo_id":"@stored_transaction(updates)"},
                {"nevra":"bash-headers-5.3-1.noarch","action":"Install","reason":"Dependency","repo_id":"@stored_transaction(fedora)"},
                {"nevra":"bash-obsolete-1-2.noarch","action":"Replaced","reason":"User","repo_id":"@System"}],
             "version":"1.0"}
            """;
        var args = Array.Empty<string>();
        var response = new FleetProcessResult(0, list, "");
        var commandCount = 0;
        var backend = new FedoraFleet((_, arguments, _, _) =>
        {
            commandCount++;
            args = arguments.ToArray();
            return Task.FromResult(response);
        }, () => Task.CompletedTask);
        var installed = await backend.ListInstalledPackages(computer);
        Assert(installed.Single().Name == "bash" && args[^1].Contains("list --json --installed") && args[^1].Contains("disablerepo"), "Installed search uses the target’s installed RPMs.");
        var candidates = await backend.SearchAvailablePackages(computer, "bash");
        Assert(candidates.Single().Name == "bash-devel" && args[^1].Contains("list --json --") && !args[^1].Contains("sudo"),
            "Available search offers only not-yet-installed matches from the target’s repositories.");
        try { await backend.SearchAvailablePackages(computer, "a; echo x"); throw new Exception("Expected validation failure."); }
        catch (IOException) { }
        Assert(commandCount == 2, "Shell syntax is rejected before running package search.");
        response = new(0, transaction, "");
        var plan = await backend.PreviewPackage(computer, candidates[0], PackageOperation.Install);
        Assert(plan.Changes is [{ Action: "Install", Reason: "User" }, { Reason: "Dependency" }, { Action: "Replaced" }] &&
            plan.Digest.Length == 64 && args[^1].Contains("--store=") && args[^1].Contains("--from-repo=") && !args[^1].Contains("sudo"),
            "Preview resolves exact versions, dependencies and removals without an installation or elevated permissions.");
        try { _ = PackageManagement.ParsePlan(candidates[0], PackageOperation.Install, transaction.Replace("@stored_transaction(updates)", "@stored_transaction(other)")); throw new Exception("Expected a mismatched repository to fail."); }
        catch (IOException) { }
        response = new(55, "", "The package transaction changed.");
        var rejected = await backend.ApplyPackage(computer, plan);
        Assert(rejected.Outcome == FleetOutcome.Failed && rejected.Summary.Contains("changed") &&
            args[^1].IndexOf("sha256sum", StringComparison.Ordinal) < args[^1].IndexOf(" replay ", StringComparison.Ordinal) &&
            args[^1].Contains(plan.Digest) && args[^1].Contains("localpkg_gpgcheck=1") && !args[^1].Contains("--ignore-extras"),
            "Replay requires the confirmed transaction and verifies signatures without ignoring changes.");
        response = new(255, "", "SSH disconnected");
        Assert((await backend.ApplyPackage(computer, plan)).Outcome == FleetOutcome.Unconfirmed, "A dropped connection does not report a successful install.");

        const string removal = """
            {"rpms":[
                {"nevra":"example-5.3-1.x86_64","action":"Remove","reason":"User","repo_id":"@System"},
                {"nevra":"example-addon-1-1.noarch","action":"Remove","reason":"Dependency","repo_id":"@System"}],
             "version":"1.0"}
            """;
        var selected = new FleetPackage("example", "0:5.3-1", "x86_64", "@commandline");
        response = new(0, removal, "");
        var removalPlan = await backend.PreviewPackage(computer, selected, PackageOperation.Remove);
        Assert(removalPlan.Changes.Length == 2 && args[^1].Contains("remove --no-autoremove --store=") &&
            args[^1].Contains("example-0:5.3-1.x86_64") && !args[^1].Contains("sudo") && !args[^1].Contains("--from-repo"),
            "Preview lists dependants and targets the installed NEVRA without requiring its originating repository.");
        foreach (var invalid in new[] { removal.Replace("example-5.3-1", "example-5.4-1"), removal.Replace("Remove", "Install") })
        {
            try { _ = PackageManagement.ParsePlan(selected, PackageOperation.Remove, invalid); throw new Exception("Expected an invalid removal to fail."); }
            catch (IOException) { }
        }
        Assert((await backend.ApplyPackage(computer, removalPlan)).Summary == "Removed example." &&
            args[^1].Contains(removalPlan.Digest) && args[^1].Contains("clean_requirements_on_remove=False") &&
            !args[^1].Contains("--ignore-extras") && !args[^1].Contains("--ignore-installed"),
            "Removal replays the reviewed transaction without allowing extra or mismatched packages.");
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
                $"sudo DNF/restart: {report.SudoUpdate}/{report.SudoRestart}; {report.OperatingSystem}; " +
                $"CPU {cpu:P0}; GPU {gpu}; memory available {second.Memory?.AvailableKiB / 1024} MiB; {second.Disks.Length} filesystems; {updates.Summary} ({updates.PendingPackages?.Length ?? 0}).");
            if (updates.PendingPackages is { Length: > 0 } packages)
                foreach (var entry in packages.Take(3)) Console.WriteLine($"  {computer.Endpoint}: {entry.Package.Name} {entry.Package.Version} ({entry.Package.Repository})");
            if (updates.Outcome == FleetOutcome.Failed) Console.Error.WriteLine(updates.Detail);
            return (computer.IsLocal || report.SshVerified) && report.SudoUpdate == true && (computer.IsLocal || report.SudoRestart == true) &&
                report.OperatingSystem is not null && cpu is not null && second.Memory is not null && second.Disks.Length > 0 && updates.Outcome == FleetOutcome.Succeeded;
        }));
        return passed.All(ok => ok) ? 0 : 1;
    }

    public static async Task<int> CheckRealPackagePreview(string endpoint, string name)
    {
        var computer = endpoint == "local" ? FleetComputer.Local : FleetInventory.Parse(endpoint).Single();
        var manager = new FedoraFleet(FleetProcess.Run, () => throw new InvalidOperationException("This test must not restart anything."));
        var installed = await manager.ListInstalledPackages(computer);
        Assert(installed.Any(package => package.Name == "bash"), $"{computer.Endpoint} supplies its installed package information.");
        var available = await manager.SearchAvailablePackages(computer, name);
        var chosen = available.FirstOrDefault(package => package.Name == name) ??
            throw new IOException($"{name} is not available to install on {computer.Endpoint}. Choose a package that is not already installed.");
        var preview = await manager.PreviewPackage(computer, chosen, PackageOperation.Install);
        var replay = await manager.PreviewPackage(computer, chosen, PackageOperation.Install);
        Assert(preview.Digest == replay.Digest, "Repeated resolution of an unchanged plan yields the same digest.");
        Assert(!(await manager.ListInstalledPackages(computer)).Any(package => package.Name == name),
            "Preparing a plan leaves the package uninstalled.");
        Console.WriteLine($"{computer.Endpoint}: {preview.Changes.Length} proposed changes for {chosen.Name} {chosen.Version} from {chosen.Repository}.");
        foreach (var change in preview.Changes) Console.WriteLine($"  {change.Action}: {change.Identity} ({change.Reason})");
        return 0;
    }

    public static async Task<int> CheckRealRemovalPreview(string endpoint, string name)
    {
        var computer = endpoint == "local" ? FleetComputer.Local : FleetInventory.Parse(endpoint).Single();
        var manager = new FedoraFleet(FleetProcess.Run, () => throw new InvalidOperationException("This test must not restart anything."));
        var installed = await manager.ListInstalledPackages(computer);
        var chosen = installed.First(package => package.Name == name);
        var plan = await manager.PreviewPackage(computer, chosen, PackageOperation.Remove);
        Assert((await manager.ListInstalledPackages(computer)).Contains(chosen), "A removal preview leaves the selected package installed.");
        Console.WriteLine($"{computer.Endpoint}: {installed.Length} installed packages; {plan.Changes.Length} changes in the removal preview.");
        foreach (var change in plan.Changes) Console.WriteLine($"  {change.Action}: {change.Identity} ({change.Reason})");
        return 0;
    }

    private static void Assert(bool predicate, string message)
    {
        if (!predicate) throw new InvalidOperationException(message);
    }
}

internal sealed class FakeFleetBackend : IFleetBackend, IFleetPackageManager
{
    public ConcurrentQueue<string> Calls { get; } = new();
    public bool OfflinePrepared { get; set; }
    public bool DemoPackageInstalled { get; private set; }
    private static readonly FleetPackage DemoPackage = new("demo-package", "1.2-3", "x86_64", "updates");
    public Dictionary<string, FleetPackageUpdate[]> PackagesByHost { get; } = [];
    public Dictionary<FleetComputer, int> SampleCounts { get; } = [];
    public Func<FleetComputer, Task<FleetStatus>?>? InspectOverride { get; init; }
    public Func<FleetComputer, Task<FleetResult>?>? CheckUpdatesOverride { get; init; }
    public Func<FleetComputer, Task<FleetResult>>? InstallOverride { get; init; }
    public Func<FleetComputer, Task<FleetResult>>? RestartOverride { get; init; }
    public Func<FleetComputer, Task<bool>>? NeedsRestartOverride { get; init; }

    public Task<FleetStatus> Inspect(FleetComputer computer)
    {
        Calls.Enqueue($"status:{computer.Host}");
        return InspectOverride?.Invoke(computer) ?? Task.FromResult(new FleetStatus("SSH reachable", ["192.0.2.15"], !computer.IsLocal, true, !computer.IsLocal && computer.Host != "alpha",
            "Fedora Linux 45",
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
        if (CheckUpdatesOverride?.Invoke(computer) is { } check) return check;
        if (computer.IsLocal && OfflinePrepared)
            return Task.FromResult(new FleetResult(FleetOutcome.Succeeded, "Restart to install",
                PendingPackages: [new(new("atomic-desktop", "2-1", "x86_64", ""), [])], RestartToInstall: true));
        var pending = PackagesByHost.GetValueOrDefault(computer.Host, []);
        return Task.FromResult(new FleetResult(FleetOutcome.Succeeded, pending.Length > 0 ? "RPM updates available" : "RPMs are up to date", PendingPackages: pending));
    }

    public Task<FleetResult> Install(FleetComputer computer)
    {
        Calls.Enqueue($"install:{computer.Host}");
        if (InstallOverride is { } install) return install(computer);
        PackagesByHost.Remove(computer.Host);
        return Task.FromResult(computer.Host switch
        {
            "failed" => new FleetResult(FleetOutcome.Failed, "Update failed"),
            "unconfirmed" => new(FleetOutcome.Unconfirmed, "Update not confirmed"),
            _ => new(FleetOutcome.Succeeded, "Update completed"),
        });
    }

    public Task<FleetResult> InstallScheduled(FleetComputer computer) => Install(computer);

    public Task<bool> NeedsRestart(FleetComputer computer)
    {
        Calls.Enqueue($"needs-restart:{computer.Host}");
        return NeedsRestartOverride?.Invoke(computer) ?? Task.FromResult(false);
    }

    public Task<FleetResult> RestartScheduled(FleetComputer computer, Action<string> progress) => Restart(computer, progress);

    public Task<FleetPackage[]> ListInstalledPackages(FleetComputer computer)
    {
        Calls.Enqueue($"installed:{computer.Host}");
        FleetPackage baseline = new("foundational-rpm", "2.0-1", "noarch", "@commandline");
        return Task.FromResult<FleetPackage[]>(DemoPackageInstalled ? [DemoPackage, baseline] : [baseline]);
    }

    public Task<FleetPackage[]> SearchAvailablePackages(FleetComputer computer, string term)
    {
        Calls.Enqueue($"search:{computer.Host}:{term}");
        return Task.FromResult(DemoPackageInstalled ? [] : new[] { DemoPackage });
    }

    public Task<FleetPackagePlan> PreviewPackage(FleetComputer computer, FleetPackage package, PackageOperation operation)
    {
        Calls.Enqueue($"preview:{operation}:{computer.Host}:{package.Name}");
        var changes = operation == PackageOperation.Install
            ? new FleetPackageChange[] { new("demo-package-1.2-3.x86_64", "Install", "User"), new("demo-library-4.0-1.x86_64", "Install", "Dependency") }
            : [new("demo-package-1.2-3.x86_64", "Remove", "User"), new("demo-addon-1-1.noarch", "Remove", "Dependency")];
        return Task.FromResult(new FleetPackagePlan(package, operation, "demo", changes));
    }

    public Task<FleetResult> ApplyPackage(FleetComputer computer, FleetPackagePlan plan)
    {
        Calls.Enqueue($"package-{(plan.Operation == PackageOperation.Install ? "install" : "remove")}:{computer.Host}:{plan.Package.Name}");
        DemoPackageInstalled = plan.Operation == PackageOperation.Install;
        return Task.FromResult(new FleetResult(FleetOutcome.Succeeded, $"{(DemoPackageInstalled ? "Installed" : "Removed")} {plan.Package.Name}."));
    }

    public Task<FleetResult> Restart(FleetComputer computer, Action<string> progress)
    {
        Calls.Enqueue($"restart:{computer.Host}");
        return RestartOverride?.Invoke(computer) ?? Task.FromResult(computer.Host == "restart-failed" ? new FleetResult(FleetOutcome.Failed, "Restart failed")
            : new(FleetOutcome.Succeeded, "Restart requested"));
    }
}
