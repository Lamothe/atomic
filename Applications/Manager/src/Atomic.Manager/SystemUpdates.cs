using System.Text.Json;
using Tmds.DBus.Protocol;

namespace Atomic.Manager;

internal sealed record SystemPackage(string Id, string Name, string Version, string Architecture, bool Blocked = false)
{
    public static SystemPackage Parse(string id, bool blocked = false)
    {
        var parts = id.Split(';');
        if (parts.Length != 4 || parts.Take(3).Any(string.IsNullOrWhiteSpace))
            throw new IOException("PackageKit returned an invalid package ID.");
        return new(id, parts[0], parts[1], parts[2], blocked);
    }
}

internal sealed record SystemUpdateState(SystemPackage[] Packages, bool Prepared = false, bool Scheduled = false,
    bool OtherOfflineUpdate = false, string? InstalledAtomicVersion = null, bool RestartRequired = false);

internal sealed record SystemUpdateNotes(string Description, string Changelog)
{
    public string Text => string.Join("\n\n", new[] { Description.Trim(), Changelog.Trim() }
        .Where(text => text.Length > 0).Distinct(StringComparer.Ordinal));
}

internal sealed record OfflineUpdateResult(bool Succeeded, SystemPackage[] Packages, DateTimeOffset? CompletedAt, string Error);

internal interface ISystemUpdates
{
    Task<SystemUpdateState> Check(bool refresh, Action<int>? progress = null);
    Task<SystemUpdateNotes?> GetNotes(string packageId);
    Task<OfflineUpdateResult?> GetLastUpdate();
    Task<SystemUpdateState> Download(string[] packageIds, Action<int>? progress = null);
    Task<SystemUpdateState> InstallLive(string[] packageIds, Action<int>? progress = null);
    Task<SystemUpdateState> Schedule();
    Task RestartToInstall();
}

internal sealed class SystemUpdates : ISystemUpdates
{
    private const string PackageKit = "org.freedesktop.PackageKit";
    private const string Manager = "/org/freedesktop/PackageKit";
    private const string Transaction = PackageKit + ".Transaction";
    private const string Offline = PackageKit + ".Offline";
    private const string Logind = "org.freedesktop.login1";
    private const string LogindPath = "/org/freedesktop/login1";
    private const string LogindManager = Logind + ".Manager";
    private const string PackageKitPreparedUpdate = "/var/lib/PackageKit/prepared-update";
    private const uint ExitSuccess = 1;
    private const uint InfoBlocked = 9;
    private const ulong FilterNone = 1UL << 1;
    private const ulong OnlyTrusted = 1UL << 1;
    private const ulong OnlyTrustedAndOnlyDownload = OnlyTrusted | (1UL << 3);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(90);

    public async Task<SystemUpdateState> Check(bool refresh, Action<int>? progress = null)
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is { } offline)
            return offline;
        if (refresh)
            // A manual check must force a refresh: with force=false PackageKit
        // honours dnf's metadata expiry and can miss newly published repos
        // (for example a fresh atomic-desktop release) for days.
        await RunTransaction(bus, "RefreshCache", "b", static (ref w) => w.WriteBool(true), TimeSpan.FromMinutes(10), progress);
        var packages = await RunTransaction(bus, "GetUpdates", "t", static (ref w) => w.WriteUInt64(FilterNone),
            TimeSpan.FromMinutes(10), progress);
        var restartRequired = false;
        foreach (var package in packages.Where(p => !p.Blocked))
        {
            try
            {
                // PackageKit restart values: 0 none, 1 session, 2 system, 3 application.
                if (await FetchDetail(bus, package.Id) is { Restart: 2 })
                    restartRequired = true;
            }
            catch (Exception error) when (error is IOException or DBusExceptionBase or TimeoutException)
            {
                restartRequired = true;
            }
        }
        return new(Sort(packages), InstalledAtomicVersion: GetInstalledAtomicVersion(), RestartRequired: restartRequired);
    }

    private static string? GetInstalledAtomicVersion()
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("/usr/bin/rpm")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-q");
            startInfo.ArgumentList.Add("--queryformat");
            startInfo.ArgumentList.Add("%{VERSION}-%{RELEASE}");
            startInfo.ArgumentList.Add("atomic-desktop");
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null || !process.WaitForExit(5000))
            {
                process?.Kill(entireProcessTree: true);
                return null;
            }
            var version = process.StandardOutput.ReadToEnd().Trim();
            return process.ExitCode == 0 && version.Length > 0 ? version : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public async Task<SystemUpdateNotes?> GetNotes(string packageId)
    {
        using var bus = SystemBus();
        return (await FetchDetail(bus, packageId))?.Notes;
    }

    private static async Task<PackageUpdateDetail?> FetchDetail(DBusConnection bus, string packageId)
    {
        PackageUpdateDetail? detail = null;
        await RunTransaction(bus, "GetUpdateDetail", "as", (ref w) => w.WriteArray(new[] { packageId }), ReplyTimeout,
            receiveDetail: received => { if (received.Id == packageId) detail = received; });
        return detail;
    }

    public async Task<SystemUpdateState> InstallLive(string[] packageIds, Action<int>? progress = null)
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is { } offline)
            return offline;
        await RunTransaction(bus, "UpdatePackages", "tas", (ref w) =>
        {
            // Trusted-only, like the offline download path: flags=0 makes
            // PackageKit treat every repo as untrusted and warn accordingly.
            w.WriteUInt64(OnlyTrusted);
            w.WriteArray(packageIds);
        }, TimeSpan.FromHours(2), progress);
        return await Check(false);
    }

    public async Task<OfflineUpdateResult?> GetLastUpdate()
    {
        var offline = await GetOfflineUpdateResult();
        var dnf = await GetDnfHistoryUpdate();
        if (dnf is null) return offline;
        // DNF history records live, offline and direct-DNF transactions alike,
        // while PackageKit's offline result only covers offline installs, so
        // prefer whichever update ran most recently.
        return offline?.CompletedAt is { } completed && completed > (dnf.CompletedAt ?? DateTimeOffset.MinValue)
            ? offline : dnf;
    }

    private async Task<OfflineUpdateResult?> GetOfflineUpdateResult()
    {
        using var bus = SystemBus();
        try
        {
            return await bus.CallMethodAsync(Message(bus, PackageKit, Manager, Offline, "GetResults"),
                static (m, _) => ReadOfflineResult(m.GetBodyReader())).WaitAsync(ReplyTimeout);
        }
        catch (DBusErrorReplyException error) when (error.ErrorName is PackageKit + ".InvalidState"
            or "org.gtk.GDBus.UnmappedGError.Quark._pk_2dengine_2derror_2dquark.Code1")
        {
            // PackageKit has no readable saved result (for example on a fresh install).
            return null;
        }
        catch (Exception error) when (error is IOException or DBusExceptionBase or TimeoutException)
        {
            // The DNF history fallback in GetLastUpdate can still answer.
            return null;
        }
    }

    private static async Task<OfflineUpdateResult?> GetDnfHistoryUpdate()
    {
        var list = await RunToolOutput("/usr/bin/dnf5", ["history", "list", "--json"]);
        if (list is null || SelectDnfTransaction(list) is not { } transaction) return null;
        var info = await RunToolOutput("/usr/bin/dnf5", ["history", "info", transaction.Id.ToString(), "--json"]);
        return new(transaction.Succeeded, info is null ? [] : ParseDnfHistoryPackages(info),
            transaction.CompletedAt, transaction.Error);
    }

    // The most recent DNF transaction that installed or upgraded packages.
    // Removals and other package-altering transactions are not updates.
    internal static (int Id, bool Succeeded, DateTimeOffset? CompletedAt, string Error)? SelectDnfTransaction(string listJson)
    {
        try
        {
            using var document = JsonDocument.Parse(listJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            (int Id, bool Succeeded, DateTimeOffset? CompletedAt, string Error, long Ended)? best = null;
            foreach (var transaction in document.RootElement.EnumerateArray())
            {
                if (transaction.ValueKind != JsonValueKind.Object ||
                    !transaction.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array ||
                    !actions.EnumerateArray().Any(action => action.ValueKind == JsonValueKind.String &&
                        action.GetString() is "Upgrade" or "Install" or "Downgrade") ||
                    !transaction.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var id))
                    continue;
                var ended = transaction.TryGetProperty("end_time", out var endElement) && endElement.TryGetInt64(out var end) && end > 0 ? end
                    : transaction.TryGetProperty("start_time", out var startElement) && startElement.TryGetInt64(out var start) ? start : 0;
                var status = transaction.TryGetProperty("status", out var statusElement) &&
                    statusElement.ValueKind == JsonValueKind.String ? statusElement.GetString() ?? "" : "";
                var succeeded = status.Equals("Ok", StringComparison.OrdinalIgnoreCase);
                var error = succeeded ? "" : status.Length > 0
                    ? $"DNF recorded this transaction as “{status}”."
                    : "DNF recorded this transaction as failed.";
                var candidate = (id, succeeded, ended > 0 ? DateTimeOffset.FromUnixTimeSeconds(ended) : (DateTimeOffset?)null, error, ended);
                if (best is null || candidate.ended > best.Value.Ended ||
                    candidate.ended == best.Value.Ended && candidate.id > best.Value.Id)
                    best = candidate;
            }
            return best is { } chosen ? (chosen.Id, chosen.Succeeded, chosen.CompletedAt, chosen.Error) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static SystemPackage[] ParseDnfHistoryPackages(string infoJson)
    {
        try
        {
            using var document = JsonDocument.Parse(infoJson);
            var root = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                ? document.RootElement[0] : document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
                return [];
            var parsed = new List<SystemPackage>();
            foreach (var package in packages.EnumerateArray())
            {
                if (package.ValueKind != JsonValueKind.Object ||
                    !package.TryGetProperty("action", out var actionElement) ||
                    actionElement.ValueKind != JsonValueKind.String ||
                    actionElement.GetString() is not ("Upgrade" or "Install" or "Downgrade") ||
                    !package.TryGetProperty("nevra", out var nevraElement) ||
                    nevraElement.ValueKind != JsonValueKind.String ||
                    nevraElement.GetString() is not { } nevra)
                    continue;
                var repository = package.TryGetProperty("repository", out var repositoryElement) &&
                    repositoryElement.ValueKind == JsonValueKind.String ? repositoryElement.GetString() ?? "installed" : "installed";
                if (ParseNevra(nevra, repository) is { } systemPackage) parsed.Add(systemPackage);
            }
            return Sort(parsed);
        }
        catch (JsonException) { return []; }
    }

    private static SystemPackage? ParseNevra(string nevra, string repository)
    {
        var archDot = nevra.LastIndexOf('.');
        var releaseDash = archDot > 0 ? nevra.LastIndexOf('-', archDot - 1) : -1;
        var versionDash = releaseDash > 0 ? nevra.LastIndexOf('-', releaseDash - 1) : -1;
        if (versionDash <= 0) return null;
        var name = nevra[..versionDash];
        var version = nevra[(versionDash + 1)..releaseDash];
        var epoch = version.IndexOf(':');
        if (epoch >= 0) version = version[(epoch + 1)..];
        // Package IDs carry version-release together, as PackageKit reports it.
        version = $"{version}-{nevra[(releaseDash + 1)..archDot]}";
        var architecture = nevra[(archDot + 1)..];
        if (name.Length == 0 || version.Length == 0 || architecture.Length == 0) return null;
        return new($"{name};{version};{architecture};{repository}", name, version, architecture);
    }

    private static async Task<string?> RunToolOutput(string tool, string[] arguments)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            try { await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            var text = await output;
            return process.ExitCode == 0 && text.Trim().Length > 0 ? text : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return null;
        }
    }

    private static OfflineUpdateResult ReadOfflineResult(Reader reader)
    {
        var success = reader.ReadBool();
        var ids = reader.ReadArrayOfString();
        _ = reader.ReadUInt32(); // PackageKit transaction role
        var seconds = reader.ReadUInt64();
        _ = reader.ReadUInt32(); // PackageKit error code
        var error = reader.ReadString();
        DateTimeOffset? completedAt = seconds is > 0 and <= 253402300799UL
            ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;
        return new(success, success ? Sort(ids.Select(id => SystemPackage.Parse(id))) : [], completedAt, error);
    }

    public async Task<SystemUpdateState> Download(string[] packageIds, Action<int>? progress = null)
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is { } offline)
            return offline;
        await RunTransaction(bus, "UpdatePackages", "tas", (ref w) =>
        {
            w.WriteUInt64(OnlyTrustedAndOnlyDownload);
            w.WriteArray(packageIds);
        }, TimeSpan.FromHours(2), progress);
        return await CheckOffline(bus) ?? throw new IOException("PackageKit did not prepare an offline update. Check for updates again.");
    }

    public async Task<SystemUpdateState> Schedule()
    {
        using var bus = SystemBus();
        return await SchedulePrepared(bus);
    }

    public async Task RestartToInstall()
    {
        using var bus = SystemBus();
        await EnsureCanReboot(bus);
        await SchedulePrepared(bus);
        try
        {
            await Reboot(bus);
        }
        catch (Exception error) when (error is DBusExceptionBase or TimeoutException)
        {
            throw new IOException($"Updates are scheduled for the next restart, but the restart could not be requested. {error.Message}", error);
        }
    }

    internal static async Task<SystemUpdateState?> GetPreparedOfflineUpdate()
    {
        if (!File.Exists(PackageKitPreparedUpdate)) return null;
        using var bus = SystemBus();
        return await CheckOffline(bus) is { Prepared: true } prepared ? prepared : null;
    }

    internal static async Task RestartComputer()
    {
        using var bus = SystemBus();
        await EnsureCanReboot(bus);
        if (File.Exists(PackageKitPreparedUpdate) && await CheckOffline(bus) is { Prepared: true, Scheduled: false })
            await SchedulePrepared(bus);
        await Reboot(bus);
    }

    internal static async Task RestartComputerUnattended()
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is not null)
            throw new IOException("An offline update is pending; an unattended restart was not requested.");
        await Call(bus, Logind, LogindPath, LogindManager, "Reboot", "b", static (ref w) => w.WriteBool(false));
    }

    private static async Task EnsureCanReboot(DBusConnection bus)
    {
        var canReboot = await bus.CallMethodAsync(Message(bus, Logind, LogindPath, LogindManager, "CanReboot"),
            static (m, _) => m.GetBodyReader().ReadString()).WaitAsync(ReplyTimeout);
        if (canReboot is not ("yes" or "challenge"))
            throw new IOException("This session is not allowed to restart the computer.");
    }

    private static Task Reboot(DBusConnection bus) =>
        Call(bus, Logind, LogindPath, LogindManager, "Reboot", "b", static (ref w) => w.WriteBool(true), interactive: true);

    private static async Task<SystemUpdateState> SchedulePrepared(DBusConnection bus)
    {
        var pending = await CheckOffline(bus);
        if (pending is not { Prepared: true, OtherOfflineUpdate: false })
            throw new IOException("The downloaded updates are no longer ready. Check for updates again.");
        if (!pending.Scheduled)
            await Call(bus, PackageKit, Manager, Offline, "Trigger", "s", static (ref w) => w.WriteString("reboot"), interactive: true);
        return await CheckOffline(bus) ?? pending with { Scheduled = true };
    }

    private static DBusConnection SystemBus() => new(new DBusConnectionOptions(DBusAddress.System!) { AutoConnect = true });

    private static async Task<SystemUpdateState?> CheckOffline(DBusConnection bus)
    {
        var properties = await bus.CallMethodAsync(Message(bus, PackageKit, Manager, "org.freedesktop.DBus.Properties",
                "GetAll", "s", static (ref w) => w.WriteString(Offline)),
            static (m, _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue()).WaitAsync(ReplyTimeout);
        var scheduled = properties["UpdateTriggered"].GetBool();
        if (properties["UpgradeTriggered"].GetBool() || HasOtherOfflineTrigger(scheduled))
            return new([], OtherOfflineUpdate: true);
        if (!properties["UpdatePrepared"].GetBool())
            return null;
        var ids = await bus.CallMethodAsync(Message(bus, PackageKit, Manager, Offline, "GetPrepared"),
            static (m, _) => m.GetBodyReader().ReadArrayOfString()).WaitAsync(ReplyTimeout);
        return ids.Length == 0 ? null : new(Sort(ids.Select(id => SystemPackage.Parse(id))), Prepared: true, Scheduled: scheduled);
    }

    private static bool HasOtherOfflineTrigger(bool packageKitScheduled) => new[] { "/system-update", "/etc/system-update" }.Any(path =>
    {
        var marker = new FileInfo(path);
        var target = marker.LinkTarget;
        return target is null ? marker.Exists || Directory.Exists(path)
            : !packageKitScheduled || !Path.GetFullPath(target, Path.GetDirectoryName(path)!).Equals(PackageKitPreparedUpdate, StringComparison.Ordinal);
    });

    private static SystemPackage[] Sort(IEnumerable<SystemPackage> packages) => packages.DistinctBy(p => p.Id)
        .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Architecture, StringComparer.Ordinal).ToArray();

    private static async Task<SystemPackage[]> RunTransaction(DBusConnection bus, string method, string signature,
        WriteBody writeBody, TimeSpan timeout, Action<int>? receiveProgress = null, Action<PackageUpdateDetail>? receiveDetail = null)
    {
        var path = await bus.CallMethodAsync(Message(bus, PackageKit, Manager, PackageKit, "CreateTransaction"),
            static (m, _) => m.GetBodyReader().ReadObjectPathAsString()).WaitAsync(ReplyTimeout);
        var packages = new List<SystemPackage>();
        var finished = new TaskCompletionSource<SystemPackage[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? details = null;
        void Receive(Notification<TransactionSignal> notification)
        {
            if (notification.IsCompletion)
                finished.TrySetException(notification.Exception);
            else if (notification.HasValue)
            {
                var signal = notification.Value;
                switch (signal.Name)
                {
                    case "Package" when method == "GetUpdates":
                        try { packages.Add(SystemPackage.Parse(signal.Text!, signal.Code == InfoBlocked)); }
                        catch (IOException invalidPackage) { finished.TrySetException(invalidPackage); }
                        break;
                    case "UpdateDetail" when receiveDetail is not null && signal.Detail is not null:
                        receiveDetail(signal.Detail);
                        break;
                    case "Progress":
                        receiveProgress?.Invoke(signal.Percent);
                        break;
                    case "ErrorCode": details = signal.Text; break;
                    case "Finished" when signal.Code == ExitSuccess: finished.TrySetResult(packages.ToArray()); break;
                    case "Finished":
                    case "Destroy":
                        finished.TrySetException(new IOException(details ?? "PackageKit did not complete the transaction."));
                        break;
                }
            }
        }
        // Match signals before starting the transaction: results may arrive before the method reply.
        using var watch = await bus.AddMatchAsync(new MatchRule
        {
            Type = MessageType.Signal, Sender = PackageKit, Interface = Transaction, Path = path,
        }, static (m, _) => ReadSignal(m), (Action<Notification<TransactionSignal>>)Receive,
            false, ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnOwnerChanged | ObserverFlags.EmitOnReaderFailed, null);
        await Call(bus, PackageKit, path, Transaction, "SetHints", "as", static (ref w) => w.WriteArray(new[] { "interactive=true" }));
        await Call(bus, PackageKit, path, Transaction, method, signature, writeBody, interactive: true);
        return await finished.Task.WaitAsync(timeout);
    }

    private sealed record PackageUpdateDetail(string Id, SystemUpdateNotes Notes, uint Restart);
    private readonly record struct TransactionSignal(string Name, uint Code = 0, string? Text = null,
        PackageUpdateDetail? Detail = null, int Percent = 0);

    private static TransactionSignal ReadSignal(Message message)
    {
        var reader = message.GetBodyReader();
        return message.MemberAsString switch
        {
            "Package" => new("Package", reader.ReadUInt32(), reader.ReadString()),
            "ErrorCode" => new("ErrorCode", reader.ReadUInt32(), reader.ReadString()),
            "Finished" => new("Finished", reader.ReadUInt32()),
            "Destroy" => new("Destroy"),
            // We don't opt into plural signals, so PackageKit sends one UpdateDetail per package.
            "UpdateDetail" => new("UpdateDetail", Detail: ReadUpdateDetail(ref reader)),
            "ProgressChanged" => ReadProgress(ref reader),
            _ => new(""),
        };
    }

    private static TransactionSignal ReadProgress(ref Reader reader)
    {
        _ = reader.ReadString();
        var percent = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        return new("Progress", Percent: (int)Math.Min(percent, 100));
    }

    private static PackageUpdateDetail ReadUpdateDetail(ref Reader reader)
    {
        var id = reader.ReadString();
        for (var i = 0; i < 5; ++i) _ = reader.ReadArrayOfString(); // updates, obsoletes and three URL lists
        var restart = reader.ReadUInt32();
        return new(id, new(reader.ReadString(), reader.ReadString()), restart);
    }

    private delegate void WriteBody(ref MessageWriter writer);

    private static Task Call(DBusConnection bus, string destination, string path, string iface, string member,
        string signature, WriteBody body, bool interactive = false) =>
        bus.CallMethodAsync(Message(bus, destination, path, iface, member, signature, body, interactive)).WaitAsync(ReplyTimeout);

    private static MessageBuffer Message(DBusConnection bus, string destination, string path, string iface, string member,
        string? signature = null, WriteBody? body = null, bool interactive = false)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, iface, member, signature,
                interactive ? MessageFlags.AllowInteractiveAuthorization : MessageFlags.None);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }
}
