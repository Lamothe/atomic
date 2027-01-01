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

if (rest.Count > 0 && rest[0] is not ("system" or "fleet"))
{
    Console.Error.WriteLine("Usage: atomic-manager [system|fleet] | check [--json] [--refresh]");
    return 2;
}

Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Manager");
const string applicationId = "atomic.manager";
// Older launchers can still pass system or fleet; both open the same window.
var app = Adw.Application.New(applicationId, (Gio.ApplicationFlags)0);
ManagerWindow? manager = null;
app.OnActivate += (_, _) =>
{
    manager ??= new ManagerWindow(app);
    manager.Window.Present();
};
return app.RunWithSynchronizationContext([applicationId]);
