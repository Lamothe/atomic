using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Atomic.Desktop.Compositor;

internal static class ShellUninstall
{
    private const string Dnf = "org.rpm.dnf.v0";
    private const string Root = "/org/rpm/dnf/v0";
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    internal static int Run(string launcher, string app)
    {
        try
        {
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? throw new IOException("No user runtime directory.");
            using var removalLock = OpenLock(Path.Combine(runtime, "atomic-uninstall.lock"));
            var directory = Path.GetDirectoryName(launcher);
            if (Path.GetFullPath(launcher) != launcher || !launcher.EndsWith(".desktop", StringComparison.Ordinal))
                throw new IOException("This is not an installed desktop launcher.");
            if (directory == "/usr/share/applications") RemoveRpm(launcher, app);
            else if (directory?.EndsWith("/exports/share/applications", StringComparison.Ordinal) == true)
                FlatpakRemoval.Run(launcher, app);
            else throw new IOException("This launcher does not belong to a supported installation.");
            return 0;
        }
        catch (Exception error)
        {
            ShellDialogProcess.Show("Could not uninstall application", app, [error.Message]);
            return 1;
        }
    }

    private static FileStream OpenLock(string path)
    {
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new IOException("Could not lock app removal. A removal may already be open.", error); }
    }

    internal static bool Confirm(string app, string description, string[] packages) =>
        ShellDialogProcess.Show($"Uninstall {app}?", description, packages, "_Uninstall") is not null;

    private static void RemoveRpm(string launcher, string app)
    {
        var start = new ProcessStartInfo("/usr/bin/rpm") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-qf", "--queryformat", "%{NAME}-%{EPOCHNUM}:%{VERSION}-%{RELEASE}.%{ARCH}\\n", "--", launcher })
            start.ArgumentList.Add(arg);
        using var rpm = Process.Start(start) ?? throw new IOException("Could not start RPM.");
        var packages = rpm.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        rpm.WaitForExit();
        if (rpm.ExitCode != 0 || packages is not [var package])
            throw new IOException("Could not identify a single installed RPM that owns this launcher.");

        using var bus = new DBusConnection(new DBusConnectionOptions(DBusAddress.System!) { AutoConnect = true });
        var session = bus.CallMethodAsync(Message(bus, Root, "SessionManager", "open_session", "a{sv}", static (ref writer) =>
        {
            var options = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("load_available_repos");
            writer.WriteVariantBool(false);
            writer.WriteDictionaryEntryStart();
            writer.WriteString("config");
            writer.WriteSignature("a{ss}");
            var config = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("clean_requirements_on_remove");
            writer.WriteString("False");
            writer.WriteDictionaryEnd(config);
            writer.WriteDictionaryEnd(options);
        }), static (m, _) => m.GetBodyReader().ReadObjectPathAsString()).WaitAsync(ReplyTimeout).GetAwaiter().GetResult();
        try
        {
            Call(bus, session, "rpm.Rpm", "remove", "asa{sv}", (ref writer) =>
            {
                writer.WriteArray(new[] { package });
                EmptyOptions(ref writer);
            });
            var (code, removals) = bus.CallMethodAsync(Message(bus, session, "Goal", "resolve", "a{sv}", EmptyOptions),
                static (m, _) => ReadRemovals(m)).WaitAsync(ReplyTimeout).GetAwaiter().GetResult();
            if (code != 0)
            {
                var problems = bus.CallMethodAsync(Message(bus, session, "Goal", "get_transaction_problems_string"),
                    static (m, _) => m.GetBodyReader().ReadArrayOfString()).WaitAsync(ReplyTimeout).GetAwaiter().GetResult();
                throw new IOException(problems.Length == 0 ? "DNF could not resolve the removal." : string.Join('\n', problems));
            }
            if (!removals.Contains(package, StringComparer.Ordinal))
                throw new IOException("DNF did not select the app's package for removal.");
            if (!Confirm(app, "DNF will remove these installed packages:", removals.Order(StringComparer.Ordinal).ToArray())) return;
            Call(bus, session, "Goal", "do_transaction", "a{sv}", static (ref writer) =>
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["comment"] = "Remove application from the ATOMIC Dashboard" }),
                timeout: Timeout.InfiniteTimeSpan);
            if (File.Exists(launcher)) throw new IOException("DNF finished but the app's launcher is still installed.");
        }
        finally
        {
            try { Call(bus, Root, "SessionManager", "close_session", "o", (ref writer) => writer.WriteObjectPath(session)); }
            catch (Exception error) { Console.Error.WriteLine($"atomic-uninstall: could not close DNF session: {error.Message}"); }
        }
    }

    private static (uint, string[]) ReadRemovals(Message message)
    {
        var reader = message.GetBodyReader();
        var items = reader.ReadArrayStart(DBusType.Struct);
        var removals = new List<string>();
        var unexpected = false;
        while (reader.HasNext(items))
        {
            var kind = reader.ReadString();
            var action = reader.ReadString();
            reader.ReadString(); // reason
            reader.ReadDictionaryOfStringToVariantValue(); // transaction attributes
            var rpm = reader.ReadDictionaryOfStringToVariantValue();
            if (kind != "Package" || action != "Remove") { unexpected = true; continue; }
            string Field(string key) => rpm[key].GetString();
            removals.Add($"{Field("name")}-{(Field("epoch") is { Length: > 0 } epoch ? epoch : "0")}:{Field("version")}-{Field("release")}.{Field("arch")}");
        }
        var result = reader.ReadUInt32();
        if (result == 0 && unexpected) throw new IOException("DNF proposed changes other than package removal.");
        return (result, removals.ToArray());
    }

    private delegate void Body(ref MessageWriter writer);
    private static void EmptyOptions(ref MessageWriter writer) => writer.WriteDictionaryEnd(writer.WriteDictionaryStart());
    private static MessageBuffer Message(DBusConnection bus, string path, string api, string method, string? signature = null, Body? body = null)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Dnf, path, $"{Dnf}.{api}", method, signature);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }
    private static void Call(DBusConnection bus, string path, string api, string method, string signature, Body body, TimeSpan? timeout = null) =>
        bus.CallMethodAsync(Message(bus, path, api, method, signature, body)).WaitAsync(timeout ?? ReplyTimeout).GetAwaiter().GetResult();
}
