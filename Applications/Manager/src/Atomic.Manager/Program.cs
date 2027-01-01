using System.Text.Json;
using Atomic.Manager;

// Arguments: [assets-dir] [system|fleet|check [--json] [--refresh]]
// The assets directory is accepted for compatibility with older launchers
// (the staged bin/atomic-manager passes it first); it is no longer used.
var rest = args.ToList();
if (rest.Count > 0 && Directory.Exists(rest[0]))
    rest.RemoveAt(0);

if (rest.Count > 0 && rest[0] == "check")
{
    try
    {
        var state = await new SystemUpdates().Check(rest.Contains("--refresh"));
        if (rest.Contains("--json"))
            Console.WriteLine(JsonSerializer.Serialize(state, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        else
        {
            foreach (var package in state.Packages)
                Console.WriteLine($"{package.Name} {package.Version} {package.Architecture}{(package.Blocked ? " (blocked)" : "")}");
            Console.WriteLine(state.Packages.Length == 0
                ? "Fedora is up to date."
                : $"{state.Packages.Length} package update(s) available.");
        }
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine($"Check failed: {error.Message}");
        return 1;
    }
}

if (rest is ["--enable-nightly-updates"] or ["--disable-nightly-updates"])
{
    try
    {
        var enable = rest[0] == "--enable-nightly-updates";
        NightlySchedule.Configure(enable);
        Console.WriteLine(enable ? "Nightly updates enabled for 4 am local time." : "Nightly updates disabled.");
        return 0;
    }
    catch (Exception error) when (FleetBatch.IsExpected(error))
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (rest is not ([] or ["system"] or ["fleet"] or ["--start-hidden"] or ["--quit"]))
{
    Console.Error.WriteLine("Usage: atomic-manager [--start-hidden|--quit] | [system|fleet] | check [--json] [--refresh] | --enable-nightly-updates | --disable-nightly-updates");
    return 2;
}

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Manager");
const string applicationId = "atomic.manager";
if (Environment.GetEnvironmentVariable("ATOMIC_START_AT_LOGIN") == "1" && rest is not ["--quit"])
    rest = ["--start-hidden"];
var hiddenLaunch = rest is ["--start-hidden"];
var quitLaunch = rest is ["--quit"];
var app = Adw.Application.New(applicationId, Gio.ApplicationFlags.DefaultFlags);
ManagerWindow? manager = null;
uint timer = 0;
app.OnStartup += (_, _) =>
{
    app.Hold();
    var schedule = new NightlySchedule(NightlySchedule.SettingsPath, NightlySchedule.StateDirectory,
        log => (manager ??= new ManagerWindow(app)).RunNightly(log));
    timer = GLib.Functions.TimeoutAdd(0, 15000, () => { _ = schedule.Tick(DateTimeOffset.Now); return true; });
};
app.OnShutdown += (_, _) =>
{
    if (timer != 0) GLib.Source.Remove(timer);
    manager?.Stop();
};
app.OnActivate += (_, _) =>
{
    if (hiddenLaunch) { hiddenLaunch = false; return; }
    (manager ??= new ManagerWindow(app)).Window.Present();
};
var quit = Gio.SimpleAction.New("quit", null);
quit.OnActivate += (_, _) =>
{
    if (manager?.Busy != true) app.Quit();
};
app.AddAction(quit);
app.Register(null);
if (quitLaunch)
{
    if (app.IsRemote)
    {
        app.ActivateAction("quit", null);
        app.GetDbusConnection()?.FlushSync(null);
    }
    return 0;
}
if (app.IsRemote) return hiddenLaunch ? 0 : app.Run([applicationId]);
return app.RunWithSynchronizationContext([applicationId]);
