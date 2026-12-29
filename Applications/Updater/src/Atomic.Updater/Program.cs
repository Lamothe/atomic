using System.Text.Json;
using Atomic.Updater;

// Arguments: [assets-dir] [system|fleet|check [--json] [--refresh]]
// The assets directory is accepted for compatibility with older launchers
// (the staged bin/atomic-updater passes it first); it is no longer used.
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

if (rest.Count > 0 && rest[0] is not ("system" or "fleet"))
{
    Console.Error.WriteLine("Usage: atomic-updater [system|fleet] | check [--json] [--refresh]");
    return 2;
}

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Updater");
const string applicationId = "atomic.updater";
var app = Adw.Application.New(applicationId, Gio.ApplicationFlags.HandlesCommandLine);
UpdaterWindow? updater = null;
app.OnCommandLine += (sender, command) =>
{
    updater ??= new UpdaterWindow(app);
    var launch = command.CommandLine.GetArguments(out _).Skip(1).FirstOrDefault();
    if (launch == "system") updater.ShowSystem();
    if (launch == "fleet") updater.ShowFleet();
    updater.Window.Present();
    return 0;
};
return app.RunWithSynchronizationContext([applicationId, .. rest]);
