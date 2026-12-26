using Tmds.DBus.Protocol;

namespace Atomic.Updater;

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
    bool OtherOfflineUpdate = false);

internal interface ISystemUpdates
{
    Task<SystemUpdateState> Check(bool refresh);
    Task<SystemUpdateState> Download(string[] packageIds);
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
    private const ulong OnlyTrustedAndOnlyDownload = (1UL << 1) | (1UL << 3);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(90);

    public async Task<SystemUpdateState> Check(bool refresh)
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is { } offline)
            return offline;
        if (refresh)
            // A manual check must force a refresh: with force=false PackageKit
        // honours dnf's metadata expiry and can miss newly published repos
        // (for example a fresh atomic-desktop release) for days.
        await RunTransaction(bus, "RefreshCache", "b", static (ref w) => w.WriteBool(true), TimeSpan.FromMinutes(10));
        var packages = await RunTransaction(bus, "GetUpdates", "t", static (ref w) => w.WriteUInt64(FilterNone),
            TimeSpan.FromMinutes(10));
        return new(Sort(packages));
    }

    public async Task<SystemUpdateState> Download(string[] packageIds)
    {
        using var bus = SystemBus();
        if (await CheckOffline(bus) is { } offline)
            return offline;
        await RunTransaction(bus, "UpdatePackages", "tas", (ref w) =>
        {
            w.WriteUInt64(OnlyTrustedAndOnlyDownload);
            w.WriteArray(packageIds);
        }, TimeSpan.FromHours(2));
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
        var canReboot = await bus.CallMethodAsync(Message(bus, Logind, LogindPath, LogindManager, "CanReboot"),
            static (m, _) => m.GetBodyReader().ReadString()).WaitAsync(ReplyTimeout);
        if (canReboot is not ("yes" or "challenge"))
            throw new IOException("This session is not allowed to restart the computer.");
        await SchedulePrepared(bus);
        try
        {
            await Call(bus, Logind, LogindPath, LogindManager, "Reboot", "b", static (ref w) => w.WriteBool(true), interactive: true);
        }
        catch (Exception error) when (error is DBusExceptionBase or TimeoutException)
        {
            throw new IOException($"Updates are scheduled for the next restart, but the restart could not be requested. {error.Message}", error);
        }
    }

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
        WriteBody writeBody, TimeSpan timeout)
    {
        var path = await bus.CallMethodAsync(Message(bus, PackageKit, Manager, PackageKit, "CreateTransaction"),
            static (m, _) => m.GetBodyReader().ReadObjectPathAsString()).WaitAsync(ReplyTimeout);
        var packages = new List<SystemPackage>();
        var finished = new TaskCompletionSource<SystemPackage[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? details = null;
        void Receive(Notification<(string Name, uint Code, string? Text)> notification)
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
        }, static (m, _) => ReadSignal(m), (Action<Notification<(string Name, uint Code, string? Text)>>)Receive,
            false, ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnOwnerChanged | ObserverFlags.EmitOnReaderFailed, null);
        await Call(bus, PackageKit, path, Transaction, "SetHints", "as", static (ref w) => w.WriteArray(new[] { "interactive=true" }));
        await Call(bus, PackageKit, path, Transaction, method, signature, writeBody, interactive: true);
        return await finished.Task.WaitAsync(timeout);
    }

    private static (string Name, uint Code, string? Text) ReadSignal(Message message)
    {
        var reader = message.GetBodyReader();
        return message.MemberAsString switch
        {
            "Package" => ("Package", reader.ReadUInt32(), reader.ReadString()),
            "ErrorCode" => ("ErrorCode", reader.ReadUInt32(), reader.ReadString()),
            "Finished" => ("Finished", reader.ReadUInt32(), null),
            "Destroy" => ("Destroy", 0, null),
            _ => ("", 0, null),
        };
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
