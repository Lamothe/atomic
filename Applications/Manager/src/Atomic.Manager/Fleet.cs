using System.Net;
using System.Text.RegularExpressions;

namespace Atomic.Manager;

internal sealed record FleetComputer(string Host, string? User = null, bool IsLocal = false)
{
    public static FleetComputer Local { get; } = new(Environment.MachineName, IsLocal: true);
    public string Endpoint => User is null ? Host : $"{User}@{Host}";
}

internal sealed class FleetInventory(string path, string? previousPath = null)
{
    private static readonly Regex HostName = new(@"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,252}\z");
    private static readonly Regex UserName = new(@"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,63}\z");

    public static FleetInventory Default()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!Path.IsPathFullyQualified(config ?? ""))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return new(Path.Combine(config!, "atomic-manager", "computers"),
            Path.Combine(config!, "atomic-updater", "computers"));
    }

    public string Read() => ReadFile(path) ?? (previousPath is null ? null : ReadFile(previousPath)) ?? "";

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(string text)
    {
        _ = Parse(text);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, text.Trim() + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static FleetComputer[] Parse(string text)
    {
        var hosts = new List<FleetComputer>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var at = line.IndexOf('@');
            var user = at < 0 ? null : line[..at];
            var host = line[(at + 1)..];
            var address = IPAddress.TryParse(host, out var ip) ? ip : null;
            if (user is not null && !UserName.IsMatch(user) || !HostName.IsMatch(host) && address is null)
                throw new FormatException($"Line {i + 1}: enter a hostname, SSH alias or IP address, optionally prefixed with user@.");
            var key = address?.ToString() ?? host.TrimEnd('.');
            if (key.Equals(FleetComputer.Local.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
                key.Equals("localhost", StringComparison.OrdinalIgnoreCase) || address is not null && IPAddress.IsLoopback(address))
                throw new FormatException($"Line {i + 1}: this computer is already listed as the management node.");
            if (!seen.Add(key))
                throw new FormatException($"Line {i + 1}: {host} is already listed.");
            hosts.Add(new(host, user));
        }
        if (hosts.Count > 32) throw new FormatException("Enter at most 32 remote computers.");
        return [.. hosts];
    }
}

internal enum FleetAction { Status, CheckUpdates, Update, Restart, UpdateAndRestart }
internal enum FleetOutcome { Succeeded, Failed, Unconfirmed }

internal sealed record FleetDisk(string Path, long TotalKiB, long AvailableKiB, string UsedPercent);
internal sealed record FleetMemory(long TotalKiB, long AvailableKiB);
internal sealed record FleetStatus(string Network, string[] Addresses, bool SshVerified, bool? SudoUpdate = null,
    bool? SudoRestart = null, string? OperatingSystem = null,
    FleetDisk[]? Disks = null, FleetMemory? Memory = null, string Detail = "", bool IsManagementNode = false);
internal sealed record FleetResult(FleetOutcome Outcome, string Summary, string Detail = "", FleetStatus? Status = null, FleetPackageUpdate[]? PendingPackages = null, bool RestartToInstall = false);

internal interface IFleetBackend
{
    Task<FleetStatus> Inspect(FleetComputer computer);
    Task<FleetMetrics> ReadMetrics(FleetComputer computer);
    Task<FleetResult> CheckUpdates(FleetComputer computer);
    Task<FleetResult> Install(FleetComputer computer);
    Task<FleetResult> InstallScheduled(FleetComputer computer);
    Task<bool> NeedsRestart(FleetComputer computer);
    Task<FleetResult> RestartScheduled(FleetComputer computer, Action<string> progress);
    Task<FleetResult> Restart(FleetComputer computer, Action<string> progress);
}

internal sealed class FleetBatch(IFleetBackend backend)
{
    public async Task Run(FleetAction action, IReadOnlyList<FleetComputer> selected,
        Action<FleetComputer, string> progress, Action<FleetComputer, FleetResult> completed)
    {
        var remotes = selected.Where(computer => !computer.IsLocal).ToArray();
        var locals = selected.Where(computer => computer.IsLocal).ToArray();
        async Task RunComputer(FleetComputer computer, Task? beforeRestart = null)
        {
            var result = await RunOne(action, computer, text => progress(computer, text), beforeRestart);
            completed(computer, result);
        }

        if (action is FleetAction.Status or FleetAction.CheckUpdates)
        {
            foreach (var group in remotes.Chunk(4)) await Task.WhenAll(group.Select(computer => RunComputer(computer)));
            foreach (var computer in locals) await RunComputer(computer);
            return;
        }

        // Begin every selected update together. The management computer can
        // update immediately too, but must stay up to see remote work finish.
        var remoteWork = Task.WhenAll(remotes.Select(computer => RunComputer(computer)));
        var localWork = Task.WhenAll(locals.Select(computer => RunComputer(computer, remoteWork)));
        await Task.WhenAll(remoteWork, localWork);
    }

    internal async Task<FleetResult> RunOne(FleetAction action, FleetComputer computer, Action<string> progress, Task? beforeRestart = null)
    {
        FleetResult? installed = null;
        try
        {
            if (action == FleetAction.Status)
            {
                progress("Checking connectivity and status…");
                var status = await backend.Inspect(computer);
                return new((computer.IsLocal || status.SshVerified) && !status.IsManagementNode ? FleetOutcome.Succeeded : FleetOutcome.Failed,
                    status.IsManagementNode ? "Use the management node row" : computer.IsLocal || status.SshVerified ? "Status checked" : "SSH not verified",
                    Status: status);
            }
            if (action == FleetAction.CheckUpdates)
            {
                progress("Checking for RPM updates…");
                return await backend.CheckUpdates(computer);
            }
            if (action is FleetAction.Update or FleetAction.UpdateAndRestart)
            {
                progress("Installing RPM updates…");
                installed = await backend.Install(computer);
                if (installed.Outcome != FleetOutcome.Succeeded) return installed;
                if (action == FleetAction.Update)
                    return installed with { Status = await RefreshStatus(computer, progress) };
            }
            if (beforeRestart is not null)
            {
                if (!beforeRestart.IsCompleted) progress("Waiting for remote computers before restart…");
                await beforeRestart;
            }
            progress("Requesting restart…");
            var restarted = await backend.Restart(computer, progress);
            if (!computer.IsLocal && restarted.Outcome == FleetOutcome.Succeeded)
                restarted = restarted with { Status = await RefreshStatus(computer, progress) };
            return installed is null ? restarted : restarted with
            {
                Summary = $"Updates completed · {restarted.Summary}",
                Detail = string.Join("\n\n", new[] { restarted.Detail, installed.Detail }.Where(text => text.Length > 0)),
            };
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(FleetOutcome.Failed, installed is not null ? "Updates completed · restart failed" : "Action failed",
                installed is null ? error.Message : $"{error.Message}\n\n{installed.Detail}");
        }
    }

    public async Task<FleetResult> RunNightlyOne(FleetComputer computer, Action<string> progress, Func<Task<bool>> allowRestart)
    {
        FleetResult? installed = null;
        try
        {
            progress("Installing nightly updates…");
            installed = await backend.InstallScheduled(computer);
            if (installed.Outcome != FleetOutcome.Succeeded) return installed;
            progress("Checking if a restart is required…");
            if (!await backend.NeedsRestart(computer))
                return installed with { Summary = "Nightly updates complete · no restart needed" };
            if (!await allowRestart())
                return new(FleetOutcome.Unconfirmed, "Nightly updates complete · restart deferred", "Other operations are still running.");
            progress("Restart required; requesting restart…");
            var restart = await backend.RestartScheduled(computer, progress);
            return restart with { Summary = $"Nightly updates complete · {restart.Summary}" };
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(FleetOutcome.Failed, installed?.Outcome == FleetOutcome.Succeeded
                ? "Nightly updates complete · could not verify or request restart" : "Nightly update failed", error.Message);
        }
    }

    private async Task<FleetStatus?> RefreshStatus(FleetComputer computer, Action<string> progress)
    {
        progress("Refreshing computer status…");
        try { return await backend.Inspect(computer); }
        catch (Exception error) when (IsExpected(error)) { return null; }
    }

    internal static bool IsExpected(Exception error) => error is IOException or UnauthorizedAccessException or TimeoutException
        or InvalidOperationException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException
        or Tmds.DBus.Protocol.DBusExceptionBase or OperationCanceledException;
}
