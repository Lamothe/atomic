using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace Atomic.Updater;

internal sealed class FedoraFleet(FleetCommand run, Func<Task> restartLocal) : IFleetBackend
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromMinutes(10);
    // Do not kill DNF in the middle of a package transaction.
    private const string BootId = "/proc/sys/kernel/random/boot_id";
    private const string InspectScript = """
        printf 'BOOT\t%s\n' "$(/usr/bin/cat /proc/sys/kernel/random/boot_id)"
        printf 'CONNECTION\t%s\n' "$SSH_CONNECTION"
        if [ -r /etc/os-release ]; then
            . /etc/os-release
            printf 'OS\t%s\n' "${PRETTY_NAME:-$NAME}"
        fi
        version=$(/usr/bin/rpm -q --queryformat '%{VERSION}-%{RELEASE}' atomic-desktop 2>/dev/null)
        case "$?" in
            0) printf 'ATOMIC\t%s\n' "$version";;
            1) if [ "$version" = 'package atomic-desktop is not installed' ]; then printf 'ATOMIC\tNot installed\n'; fi;;
        esac
        /usr/bin/df -Pk / /boot /home /var 2>/dev/null | /usr/bin/awk 'NR > 1 && !seen[$6]++ {printf "DISK\t%s\t%s\t%s\t%s\n", $6, $2, $4, $5}'
        /usr/bin/awk '/^MemTotal:/ {t=$2} /^MemAvailable:/ {a=$2} END {if (t != "" && a != "") printf "MEM\t%s\t%s\n", t, a}' /proc/meminfo
        if /usr/bin/sudo -n -k /usr/bin/dnf --version >/dev/null 2>&1; then printf 'SUDO_DNF\tyes\n'; else printf 'SUDO_DNF\tno\n'; fi
        if /usr/bin/sudo -n -k /usr/bin/systemctl --dry-run reboot >/dev/null 2>&1; then printf 'SUDO_RESTART\tyes\n'; else printf 'SUDO_RESTART\tno\n'; fi
        """;
    private const string OfflineGuard = """
        if [ -e /system-update ] || [ -L /system-update ] || [ -e /etc/system-update ] || [ -L /etc/system-update ] || [ -s /var/lib/PackageKit/prepared-update ]; then
            echo 'An offline update is prepared or scheduled. Finish it using the updater on this computer before installing live updates.' >&2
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
        var disks = fields["DISK"].Select(line => line is [_, var path, var total, var available, var percent] &&
            long.TryParse(total, CultureInfo.InvariantCulture, out var size) && size > 0 &&
            long.TryParse(available, CultureInfo.InvariantCulture, out var free) && free >= 0 ? new FleetDisk(path, size, free, percent) : null)
            .OfType<FleetDisk>().ToArray();
        var memory = fields["MEM"].FirstOrDefault() is [_, var totalMem, var availableMem] &&
            long.TryParse(totalMem, CultureInfo.InvariantCulture, out var totalKiB) && totalKiB > 0 &&
            long.TryParse(availableMem, CultureInfo.InvariantCulture, out var availableKiB) && availableKiB >= 0 && availableKiB <= totalKiB
            ? new FleetMemory(totalKiB, availableKiB) : null;
        var error = !ssh && !local ? string.Join('\n', response.Error.Split('\n')
            .Where(line => !line.StartsWith("debug", StringComparison.Ordinal))).Trim() : "";
        return new(network, string.IsNullOrWhiteSpace(address) ? [] : [address], ssh, Flag("SUDO_DNF"), Flag("SUDO_RESTART"),
            Field("OS"), Field("ATOMIC"), disks, memory, ssh || local || error.Length > 0 ? error : "SSH did not return a status report.");
    }

    public async Task<FleetResult> CheckUpdates(FleetComputer computer)
    {
        var response = await Shell(computer, "exec /usr/bin/dnf --quiet --assumeyes --refresh --setopt='*.skip_if_unavailable=False' check-upgrade", UpdateCheckTimeout);
        return response.ExitCode switch
        {
            0 => new(FleetOutcome.Succeeded, "RPMs are up to date", response.Log, UpdatesAvailable: false),
            100 => new(FleetOutcome.Succeeded, "RPM updates available", response.Log, UpdatesAvailable: true),
            _ => new(FleetOutcome.Failed, "Couldn’t check for updates", response.Log),
        };
    }

    public async Task<FleetResult> Install(FleetComputer computer)
    {
        try
        {
            var response = await Shell(computer, ForMutation(computer, OfflineGuard + "\n" +
                "exec /usr/bin/sudo -n -k /usr/bin/dnf --assumeyes --refresh --setopt='*.skip_if_unavailable=False' upgrade"), Timeout.InfiniteTimeSpan);
            return response.ExitCode switch
            {
                0 => new(FleetOutcome.Succeeded, "Update completed", response.Log),
                255 when !computer.IsLocal => new(FleetOutcome.Unconfirmed, "SSH failed · update not confirmed", response.Log),
                _ => new(FleetOutcome.Failed, "Update failed or did not start", response.Log),
            };
        }
        catch (TimeoutException error)
        {
            return new(FleetOutcome.Unconfirmed, "Update not confirmed", error.Message);
        }
    }

    public async Task<FleetResult> Restart(FleetComputer computer, Action<string> progress)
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
            response = await Shell(computer, ForMutation(computer, """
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

    private Task<FleetProcessResult> Shell(FleetComputer computer, string script, TimeSpan timeout, bool verbose = false)
    {
        script = "export LC_ALL=C\n" + script;
        if (computer.IsLocal) return run("/bin/sh", ["-c", script], timeout);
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
        return run("/usr/bin/ssh", arguments, timeout);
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
