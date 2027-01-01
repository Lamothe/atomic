using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace Atomic.Manager;

internal sealed class FedoraFleet(FleetCommand run, Func<Task> restartLocal, Func<Task>? restartLocalScheduled = null) : IFleetBackend, IFleetPackageManager
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromMinutes(10);
    // Do not kill DNF in the middle of a package transaction.
    private const string BootId = "/proc/sys/kernel/random/boot_id";
    private const string BootScript = """
        printf 'BOOT\t%s\n' "$(/usr/bin/cat /proc/sys/kernel/random/boot_id)"
        """;
    private const string InspectScript = BootScript + "\n" + FleetMetrics.Resources + "\n" + """
        printf 'CONNECTION\t%s\n' "$SSH_CONNECTION"
        if [ -r /etc/os-release ]; then
            . /etc/os-release
            printf 'OS\t%s\n' "${PRETTY_NAME:-$NAME}"
        fi
        if /usr/bin/sudo -n -k /usr/bin/dnf --version >/dev/null 2>&1; then printf 'SUDO_DNF\tyes\n'; else printf 'SUDO_DNF\tno\n'; fi
        if /usr/bin/sudo -n -k /usr/bin/systemctl --dry-run reboot >/dev/null 2>&1; then printf 'SUDO_RESTART\tyes\n'; else printf 'SUDO_RESTART\tno\n'; fi
        """;
    private const string OfflineGuard = """
        if [ -e /system-update ] || [ -L /system-update ] || [ -e /etc/system-update ] || [ -L /etc/system-update ] || [ -s /var/lib/PackageKit/prepared-update ]; then
            echo 'An offline update is prepared or scheduled. Finish it before changing packages. Use Restart for prepared local or already scheduled updates.' >&2
            exit 52
        fi
        """;
    private static readonly Regex Connecting = new(@"^debug1: Connecting to .* \[(?<ip>[^\]]+)\] port \d+\.", RegexOptions.Multiline);

    public async Task<FleetStatus> Inspect(FleetComputer computer)
    {
        FleetProcessResult response;
        try { response = await Shell(computer, InspectScript, ProbeTimeout, verbose: !computer.IsLocal); }
        catch (Exception error) when (!computer.IsLocal && FleetBatch.IsExpected(error))
        {
            return new("Connectivity not confirmed", await Resolve(computer.Host), false, Detail: error.Message);
        }
        if (computer.IsLocal && response.ExitCode != 0)
            throw new IOException(response.Log.Length > 0 ? response.Log : "Status check failed.");
        var status = ParseStatus(response, computer.IsLocal);
        if (computer.IsLocal)
        {
            var local = LocalAddresses();
            return status with { Addresses = local, Network = local.Length == 0 ? "No active non-loopback IP address" : "Local network configured" };
        }
        if (status.Addresses.Length == 0) status = status with { Addresses = await Resolve(computer.Host) };
        return ReadBootId(response.Output) == ReadLocalBootId() && status.SshVerified
            ? status with { IsManagementNode = true, Detail = "This endpoint is the management node. Use its local row instead." }
            : status;
    }

    internal static FleetStatus ParseStatus(FleetProcessResult response, bool local)
    {
        var fields = ReadFields(response.Output).ToLookup(fields => fields[0]);
        string? Field(string key) => fields[key].FirstOrDefault() is [_, { Length: > 0 } value, ..] ? value : null;
        bool? Flag(string key) => Field(key) switch { "yes" => true, "no" => false, _ => null };
        var connection = Field("CONNECTION")?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var address = connection is { Length: 4 } && IPAddress.TryParse(connection[2], out var server) ? server.ToString()
            : Connecting.Matches(response.Error).LastOrDefault()?.Groups["ip"].Value;
        var ssh = !local && response.ExitCode == 0 && ReadBootId(response.Output) is not null;
        var network = ssh || response.Error.Contains("debug1: Connection established.", StringComparison.Ordinal) ? "SSH reachable"
            : response.Error.Contains("Connection refused", StringComparison.Ordinal) ? "SSH port refused the connection" : "Connectivity not confirmed";
        var (disks, memory) = FleetMetrics.ParseResources(fields);
        var error = !ssh && !local ? string.Join('\n', response.Error.Split('\n')
            .Where(line => !line.StartsWith("debug", StringComparison.Ordinal))).Trim() : "";
        return new(network, string.IsNullOrWhiteSpace(address) ? [] : [address], ssh, Flag("SUDO_DNF"), Flag("SUDO_RESTART"),
            Field("OS"), disks, memory, ssh || local || error.Length > 0 ? error : "SSH did not return a status report.");
    }

    public async Task<FleetMetrics> ReadMetrics(FleetComputer computer)
    {
        var response = await Shell(computer, BootScript + "\n" + FleetMetrics.Resources + "\n" + FleetMetrics.Usage, ProbeTimeout);
        if (response.ExitCode != 0 || ReadBootId(response.Output) is not { } bootId)
            throw new IOException(response.Error.Trim() is { Length: > 0 } error ? error : "No resource sample was returned.");
        return FleetMetrics.Parse(bootId, ReadFields(response.Output).ToLookup(fields => fields[0]));
    }

    public async Task<FleetResult> CheckUpdates(FleetComputer computer)
    {
        if (computer.IsLocal && await SystemUpdates.GetPreparedOfflineUpdate() is { } offline)
        {
            var prepared = offline.Packages.Select(package => new FleetPackageUpdate(
                new(package.Name, package.Version, package.Architecture, ""), [])).ToArray();
            return new(FleetOutcome.Succeeded, "Restart to install", "A PackageKit offline update is already prepared. Use Restart to install it.",
                PendingPackages: prepared, RestartToInstall: true);
        }
        var response = await Shell(computer, "exec /usr/bin/dnf --quiet --assumeyes --refresh --setopt='*.skip_if_unavailable=False' check-upgrade --json",
            UpdateCheckTimeout, structuredOutput: true);
        if (response.ExitCode is not (0 or 100))
            return new(FleetOutcome.Failed, "Couldn’t check for updates", response.Log);
        if (response.OutputTruncated)
            return new(FleetOutcome.Failed, "Couldn’t check for updates", "DNF returned a package list larger than Manager can read.");
        try
        {
            var packages = FleetPackages.ParseUpdates(response.Output);
            if (packages.Length == 0 && response.ExitCode == 100)
                return new(FleetOutcome.Failed, "Couldn’t check for updates", "DNF reported updates but returned an empty package list.");
            return new(FleetOutcome.Succeeded, packages.Length == 0 ? "RPMs are up to date" : "RPM updates available", PendingPackages: packages);
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            return new(FleetOutcome.Failed, "Couldn’t check for updates", "DNF did not return a readable pending package list.");
        }
    }

    public async Task<FleetPackage[]> ListInstalledPackages(FleetComputer computer)
    {
        var response = await Shell(computer, "exec /usr/bin/dnf --quiet --disablerepo='*' list --json --installed",
            ProbeTimeout, structuredOutput: true);
        return PackageManagement.ParseSearch(Structured(response, "Couldn’t list installed packages."), "", installed: true);
    }

    public async Task<FleetPackage[]> SearchAvailablePackages(FleetComputer computer, string term)
    {
        if (!PackageManagement.SearchTerm().IsMatch(term)) throw new IOException("Enter at least two characters from a package name.");
        var response = await Shell(computer, $"exec /usr/bin/dnf --quiet --assumeyes --setopt='*.skip_if_unavailable=False' list --json -- '*{term}*'",
            UpdateCheckTimeout, structuredOutput: true);
        return PackageManagement.ParseSearch(Structured(response, "Couldn’t search for packages."), term, installed: false);
    }

    public async Task<FleetPackagePlan> PreviewPackage(FleetComputer computer, FleetPackage package, PackageOperation operation)
    {
        var response = await Shell(computer, ForMutation(computer, OfflineGuard + "\n" + StoreTransaction(package, operation) + "\n" +
            "/usr/bin/cat \"$work/plan/transaction.json\""), UpdateCheckTimeout, structuredOutput: true);
        return PackageManagement.ParsePlan(package, operation, Structured(response, "Couldn’t prepare the package transaction."));
    }

    public async Task<FleetResult> ApplyPackage(FleetComputer computer, FleetPackagePlan plan)
    {
        if (plan.Digest.Length != 64 || plan.Digest.Any(character => !char.IsAsciiHexDigitLower(character)))
            throw new IOException("Invalid package preview. Create a new preview.");
        const string changed = "The package transaction changed. Review a new preview before continuing.";
        var remove = plan.Operation == PackageOperation.Remove;
        var replayOptions = remove ? "--disablerepo='*' --setopt=clean_requirements_on_remove=False"
            : "--setopt='*.skip_if_unavailable=False' --setopt=gpgcheck=1 --setopt='*.gpgcheck=1' --setopt=localpkg_gpgcheck=1";
        var apply = $$"""
            if ! printf '%s  %s\n' '{{plan.Digest}}' "$work/plan/transaction.json" | /usr/bin/sha256sum --status --check -; then
                echo '{{changed}}' >&2
                exit 55
            fi
            {{OfflineGuard}}
            /usr/bin/sudo -n -k /usr/bin/dnf --assumeyes {{replayOptions}} replay "$work/plan"
            """;
        var response = await Shell(computer, ForMutation(computer, OfflineGuard + "\n" + StoreTransaction(plan.Package, plan.Operation) + "\n" + apply), Timeout.InfiniteTimeSpan);
        return response.ExitCode switch
        {
            0 => new(FleetOutcome.Succeeded, $"{(remove ? "Removed" : "Installed")} {plan.Package.Name}.", response.Log),
            55 => new(FleetOutcome.Failed, changed, response.Error.Trim()),
            255 when !computer.IsLocal => new(FleetOutcome.Unconfirmed, $"SSH connection lost. {(remove ? "Removal" : "Installation")} could not be confirmed.", response.Log),
            _ => new(FleetOutcome.Failed, $"Couldn’t {(remove ? "remove" : "install")} the package.", response.Log),
        };
    }

    private static string StoreTransaction(FleetPackage package, PackageOperation operation)
    {
        var identity = PackageManagement.ExactPackage(package, operation);
        var command = operation == PackageOperation.Remove
            ? "--disablerepo='*' remove --no-autoremove"
            : "--setopt='*.skip_if_unavailable=False' --setopt=gpgcheck=1 --setopt='*.gpgcheck=1' install";
        var repository = operation == PackageOperation.Install ? $"--from-repo='{package.Repository}' " : "";
        // --store resolves a transaction without applying it. For removal,
        // keep unused dependencies; DNF still reports required dependent removals.
        return $$"""
            work=$(/usr/bin/mktemp -d) || exit 1
            trap '/usr/bin/rm -rf -- "$work"' EXIT
            if ! /usr/bin/dnf --quiet --assumeyes {{command}} --store="$work/plan" {{repository}}-- '{{identity}}' >&2; then exit 54; fi
            if [ ! -s "$work/plan/transaction.json" ]; then echo 'DNF did not propose a package transaction.' >&2; exit 54; fi
            """;
    }

    private static string Structured(FleetProcessResult response, string message)
    {
        if (response.ExitCode != 0)
            throw new IOException(FleetRow.ShortDetail(response.Error) ?? message);
        if (response.OutputTruncated) throw new IOException("DNF returned more package data than Manager can read. Try a narrower search.");
        return response.Output;
    }

    public Task<FleetResult> Install(FleetComputer computer) => InstallCore(computer, scheduled: false);

    public Task<FleetResult> InstallScheduled(FleetComputer computer) => InstallCore(computer, scheduled: true);

    private const string LegacyScheduleGuard = """
        if [ -e /etc/cron.d/daily-system-updates ]; then
            echo 'The old 4 am update cron job is still installed.' >&2
            exit 56
        fi
        """;

    private async Task<FleetResult> InstallCore(FleetComputer computer, bool scheduled)
    {
        try
        {
            var response = await Shell(computer, ForMutation(computer, (scheduled ? LegacyScheduleGuard + "\n" : "") + OfflineGuard + "\n" +
                "exec /usr/bin/sudo -n -k /usr/bin/dnf --assumeyes --refresh --setopt='*.skip_if_unavailable=False' upgrade"), Timeout.InfiniteTimeSpan);
            return response.ExitCode switch
            {
                0 => new(FleetOutcome.Succeeded, "Update completed", response.Log),
                56 when scheduled => new(FleetOutcome.Failed, "Nightly update skipped · old cron job still installed", response.Log),
                255 when !computer.IsLocal => new(FleetOutcome.Unconfirmed, "SSH failed · update not confirmed", response.Log),
                _ => new(FleetOutcome.Failed, "Update failed or did not start", response.Log),
            };
        }
        catch (TimeoutException error)
        {
            return new(FleetOutcome.Unconfirmed, "Update not confirmed", error.Message);
        }
    }

    public async Task<bool> NeedsRestart(FleetComputer computer)
    {
        var response = await Shell(computer, "exec /usr/bin/dnf --quiet needs-restarting --json", ProbeTimeout, structuredOutput: true);
        try
        {
            if (!response.OutputTruncated && response.ExitCode is 0 or 1)
            {
                using var document = System.Text.Json.JsonDocument.Parse(response.Output);
                var root = document.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Array && root.GetArrayLength() == 1 &&
                    root[0].ValueKind == System.Text.Json.JsonValueKind.Object &&
                    root[0].TryGetProperty("type", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString() == "reboot" &&
                    root[0].TryGetProperty("reboot_required", out var required))
                {
                    if (response.ExitCode == 0 && required.ValueKind == System.Text.Json.JsonValueKind.False) return false;
                    if (response.ExitCode == 1 && required.ValueKind == System.Text.Json.JsonValueKind.True) return true;
                }
            }
        }
        catch (System.Text.Json.JsonException) { }
        throw new IOException(FleetRow.ShortDetail(response.Error) ?? "DNF did not return a valid restart recommendation.");
    }

    public async Task<FleetResult> RestartScheduled(FleetComputer computer, Action<string> progress)
    {
        if (!computer.IsLocal) return await RestartCore(computer, progress, scheduled: true);
        await (restartLocalScheduled ?? throw new InvalidOperationException("Unattended local restart is not configured."))();
        return new(FleetOutcome.Succeeded, "Restart requested");
    }

    public Task<FleetResult> Restart(FleetComputer computer, Action<string> progress) => RestartCore(computer, progress, scheduled: false);

    private async Task<FleetResult> RestartCore(FleetComputer computer, Action<string> progress, bool scheduled)
    {
        if (computer.IsLocal)
        {
            await restartLocal();
            return new(FleetOutcome.Succeeded, "Restart requested");
        }
        // Leave time for SSH to report acceptance before shutdown. Verify by
        // boot ID, not merely by reconnecting to a still-running computer.
        FleetProcessResult response;
        try
        {
            response = await Shell(computer, ForMutation(computer, (scheduled ? LegacyScheduleGuard + "\n" + OfflineGuard + "\n" : "") + """
                printf 'BOOT\t%s\n' "$boot"
                exec /usr/bin/sudo -n -k /usr/bin/systemctl --when=+15s reboot
                """), ProbeTimeout);
        }
        catch (TimeoutException error) { return new(FleetOutcome.Unconfirmed, "Restart not confirmed", error.Message); }
        var bootId = ReadBootId(response.Output);
        if (response.ExitCode != 0 && (response.ExitCode != 255 || bootId is null))
            return new(response.ExitCode == 255 ? FleetOutcome.Unconfirmed : FleetOutcome.Failed,
                response.ExitCode == 255 ? "Restart not confirmed" : "Restart failed", response.Log);
        if (bootId is null) return new(FleetOutcome.Unconfirmed, "Restart not confirmed", response.Log);
        progress("Waiting for SSH after restart…");
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMinutes(3))
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            try
            {
                var probe = await Shell(computer, $"printf 'BOOT\\t%s\\n' \"$(/usr/bin/cat {BootId})\"", ProbeTimeout);
                if (probe.ExitCode == 0 && ReadBootId(probe.Output) is { } current && current != bootId)
                    return new(FleetOutcome.Succeeded, "Restarted · SSH is back");
            }
            catch (TimeoutException) { }
        }
        return new(FleetOutcome.Unconfirmed, "Restart not confirmed",
            "A new boot could not be verified over SSH within three minutes. Check status before trying again.");
    }

    private Task<FleetProcessResult> Shell(FleetComputer computer, string script, TimeSpan timeout, bool verbose = false, bool structuredOutput = false)
    {
        script = "export LC_ALL=C\n" + script;
        if (computer.IsLocal) return run("/bin/sh", ["-c", script], timeout, structuredOutput);
        var arguments = new List<string>
        {
            "-T", "-n", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no",
            "-o", "ConnectTimeout=5", "-o", "ConnectionAttempts=1", "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=3",
            "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no",
            "-o", "ForwardX11=no", "-o", "PermitLocalCommand=no", "-o", "RemoteCommand=none",
            "-o", verbose ? "LogLevel=DEBUG1" : "LogLevel=ERROR",
        };
        if (computer.User is { } user) arguments.AddRange(["-l", user]);
        arguments.AddRange(["--", computer.Host, "/bin/sh", "-c", "'" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "'"]);
        return run("/usr/bin/ssh", arguments, timeout, structuredOutput);
    }

    // An SSH alias can resolve to the local computer. Compare boot IDs on the
    // same connection before changing anything so an alias cannot skip opt-in.
    private static string ForMutation(FleetComputer computer, string script) => computer.IsLocal ? script : $"""
        boot=$(/usr/bin/cat {BootId})
        if [ -z "$boot" ] || [ "$boot" = '{ReadLocalBootId():D}' ]; then
            echo 'This endpoint is the management node or its boot ID is unavailable. No changes were made.' >&2
            exit 53
        fi
        {script}
        """;

    private static IEnumerable<string[]> ReadFields(string text) => text.Split('\n').Select(line => line.TrimEnd('\r').Split('\t'));
    private static Guid? ReadBootId(string text) => ReadFields(text).FirstOrDefault(parts => parts is ["BOOT", _]) is [_, var id] &&
        Guid.TryParseExact(id, "D", out var parsed) ? parsed : null;
    private static Guid ReadLocalBootId() => Guid.TryParseExact(File.ReadAllText(BootId).Trim(), "D", out var id) ? id
        : throw new IOException("Couldn’t read the management node’s boot ID.");

    private static async Task<string[]> Resolve(string host)
    {
        try { return (await Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromSeconds(3))).Select(ip => ip.ToString()).ToArray(); }
        catch (Exception error) when (error is System.Net.Sockets.SocketException or TimeoutException) { return []; }
    }

    private static string[] LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
        .Select(info => info.Address).Where(address => !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal)
        .Select(address => address.ToString()).Distinct().ToArray();
}
