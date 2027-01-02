using Atomic.Scheduling;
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

if (rest is ["scheduler-jobs"])
{
    var legacy = File.Exists(SchedulerJobs.LegacyNightly);
    Job[] jobs = [new(SchedulerJobs.Fleet, "Nightly fleet update", true, legacy ? "04:00" : null,
        legacy ? [0, 1, 2, 3, 4, 5, 6] : null)];
    Console.WriteLine(JsonSerializer.Serialize(jobs, SchedulerJobs.Json));
    return 0;
}
if (rest is ["scheduler-run", SchedulerJobs.Fleet])
{
    JobResult result;
    try
    {
        using var lease = ScheduledFleet.TryLease(exclusive: true);
        if (File.Exists(SchedulerJobs.LegacyNightly))
            result = JobResult.Blocked("Retire the old nightly schedule before running from Scheduler.");
        else if (lease is null) result = JobResult.Blocked("Another Manager update or restart is running.");
        else
        {
            var backend = new FedoraFleet(FleetProcess.Run, SystemUpdates.RestartComputer, SystemUpdates.RestartComputerUnattended);
            result = await new ScheduledFleet(backend).Run(FleetInventory.Parse(FleetInventory.Default().Read()), Console.Error.WriteLine);
        }
    }
    catch (Exception error) when (FleetBatch.IsExpected(error) || error is FormatException)
    { result = JobResult.Failed(error.Message); }
    Console.WriteLine(JsonSerializer.Serialize(result, SchedulerJobs.Json));
    return result.Outcome == "Succeeded" ? 0 : 1;
}
if (rest is ["--enable-nightly-updates"] or ["--disable-nightly-updates"])
{
    Console.Error.WriteLine("Use ATOMIC Scheduler to change nightly fleet updates.");
    return 2;
}

if (rest is not ([] or ["system"] or ["fleet"] or ["--start-hidden"] or ["--quit"]))
{
    Console.Error.WriteLine("Usage: atomic-manager [--start-hidden|--quit] | [system|fleet] | check [--json] [--refresh]");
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
app.OnStartup += (_, _) => app.Hold();
app.OnShutdown += (_, _) => manager?.Stop();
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
