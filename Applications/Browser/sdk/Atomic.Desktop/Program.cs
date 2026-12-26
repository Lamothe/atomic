using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using Atomic.Vault;

if (args is ["vault-rewrap"])
{
    try
    {
        var input = await Console.In.ReadLineAsync();
        var rewrap = JsonSerializer.Deserialize<RewrapRequest>(input ?? "null", CloudVault.Json)
            ?? throw new InvalidOperationException("A vault request is required.");
        CloudVault.Rewrap(rewrap.Directory, rewrap.CurrentCredential, rewrap.NewCredential);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true }, CloudVault.Json));
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { error = error.Message }, CloudVault.Json));
        return 1;
    }
    return 0;
}

if (args is ["cloud-vault" or "vault-sync"])
{
    try
    {
        var input = await Console.In.ReadLineAsync();
        if (args[0] == "vault-sync")
        {
            var vaultRequest = JsonSerializer.Deserialize<VaultSyncRequest>(input ?? "null", CloudVault.Json)
                ?? throw new InvalidOperationException("A vault request is required.");
            var entries = CloudVault.SyncEntries(vaultRequest);
            Console.WriteLine(JsonSerializer.Serialize(new { entries }, CloudVault.Json));
        }
        else
        {
            var request = JsonSerializer.Deserialize<CloudRequest>(input ?? "null", CloudVault.Json)
                ?? throw new InvalidOperationException("A vault request is required.");
            var local = CloudVault.Sync(request);
            Console.WriteLine(JsonSerializer.Serialize(new { local }, CloudVault.Json));
        }
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { error = error.Message }, CloudVault.Json));
        return 1;
    }
    return 0;
}

var project = FindProject();
if (project is null)
{
    Console.Error.WriteLine("Could not find ATOMIC's Electron files. Run npm ci and npm run setup in the project folder.");
    return 1;
}

var start = new ProcessStartInfo
{
    UseShellExecute = false,
    WorkingDirectory = project,
};
// Prefer the suite's shared Electron (staged builds strip Browser's private
// copy); fall back to this project's own Electron for development runs.
var sharedElectron = SharedElectron(project);
if (sharedElectron is not null)
{
    start.FileName = sharedElectron;
    start.ArgumentList.Add(project);
}
else
{
    start.FileName = "node";
    start.ArgumentList.Add(Path.Combine(project, "node_modules", "electron", "cli.js"));
    start.ArgumentList.Add(".");
}
foreach (var argument in args)
    start.ArgumentList.Add(argument);
start.Environment["ATOMIC_DESKTOP_CORE"] = Assembly.GetExecutingAssembly().Location;

using var electron = Process.Start(start) ?? throw new InvalidOperationException("Electron could not start.");
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    if (!electron.HasExited) electron.Kill(entireProcessTree: true);
};
await electron.WaitForExitAsync();
return electron.ExitCode;

static string? SharedElectron(string project)
{
    var overridePath = Environment.GetEnvironmentVariable("ATOMIC_ELECTRON_BINARY");
    if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
        return overridePath;
    // project is <suite>/Applications/Browser; the shared runtime lives at
    // <suite>/electron/electron in staged suite trees.
    var suiteRoot = Directory.GetParent(project)?.Parent?.FullName;
    var candidate = suiteRoot is null ? null : Path.Combine(suiteRoot, "electron", "electron");
    return candidate is not null && File.Exists(candidate) ? candidate : null;
}

static string? FindProject()
{
    for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
    {
        if (File.Exists(Path.Combine(folder.FullName, "src", "main.cjs")) &&
            File.Exists(Path.Combine(folder.FullName, "node_modules", "electron", "cli.js")))
            return folder.FullName;
    }
    return null;
}
