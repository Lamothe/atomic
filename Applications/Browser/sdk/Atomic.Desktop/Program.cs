using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using Atomic.Vault;

if (args is ["bookmark-drive"])
    return await BookmarkDriveWorker.RunAsync();

if (args is ["vault-rewrap-interactive"])
{
    try
    {
        var defaultDirectory = VaultDirectory(CloudVaultStorage.GoogleDriveRoot(UserHome()));
        Console.Write($"Vault directory [{defaultDirectory}]: ");
        var directory = (await Console.In.ReadLineAsync())?.Trim();
        directory = string.IsNullOrWhiteSpace(directory) ? defaultDirectory : VaultDirectory(directory);
        var current = ReadMasked("Current vault credential: ");
        var next = ReadMasked("New credential (your login password): ");
        var confirm = ReadMasked("Repeat new credential: ");
        if (next != confirm)
        {
            Console.Error.WriteLine("New credentials do not match.");
            return 1;
        }
        CloudVault.Rewrap(directory, current, next);
        var masterKey = CloudVault.UnwrapMasterKey(directory, next);
        if (masterKey is null)
        {
            Console.Error.WriteLine("Rewrap failed: no vault file was found.");
            return 1;
        }
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(masterKey);
        Console.WriteLine("Vault rewrapped and verified with the new credential.");
        Console.Write("Add a PIN slot so PIN sign-in also unlocks the vault? [y/N]: ");
        var answer = (await Console.In.ReadLineAsync())?.Trim();
        if (answer is "y" or "Y")
        {
            var pin = ReadMasked("PIN: ");
            var pinConfirm = ReadMasked("Repeat PIN: ");
            if (pin != pinConfirm)
            {
                Console.Error.WriteLine("PINs do not match; no slot was added.");
                return 1;
            }
            CloudVault.AddCredentialSlot(directory, next, "pin", pin);
            var pinKey = CloudVault.UnwrapMasterKey(directory, pin);
            if (pinKey is null)
            {
                Console.Error.WriteLine("PIN slot verification failed.");
                return 1;
            }
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pinKey);
            Console.WriteLine("PIN slot added and verified.");
        }
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"Rewrap failed: {error.Message}");
        return 1;
    }
    return 0;
}

if (args is ["vault-rewrap"])
{
    try
    {
        var input = await Console.In.ReadLineAsync();
        var rewrap = JsonSerializer.Deserialize<RewrapRequest>(input ?? "null", CloudVault.Json)
            ?? throw new InvalidOperationException("A vault request is required.");
        CloudVault.Rewrap(VaultDirectory(rewrap.Directory), rewrap.CurrentCredential, rewrap.NewCredential);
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
            var entries = CloudVault.SyncEntries(vaultRequest with
            {
                Directory = VaultDirectory(vaultRequest.Directory, create: true),
            });
            Console.WriteLine(JsonSerializer.Serialize(new { entries }, CloudVault.Json));
        }
        else
        {
            var request = JsonSerializer.Deserialize<CloudRequest>(input ?? "null", CloudVault.Json)
                ?? throw new InvalidOperationException("A vault request is required.");
            var local = CloudVault.Sync(request with { Directory = VaultDirectory(request.Directory, create: true) });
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

static string UserHome() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

static string VaultDirectory(string directory, bool create = false) =>
    CloudVaultStorage.ResolveDirectory(UserHome(), directory, create);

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

static string ReadMasked(string prompt)
{
    Console.Write(prompt);
    if (Console.IsInputRedirected)
        return Console.ReadLine() ?? "";
    try
    {
        RunStty("-echo");
        return Console.ReadLine() ?? "";
    }
    finally
    {
        try { RunStty("echo"); } catch (Exception) { }
        Console.WriteLine();
    }
}

static void RunStty(string argument)
{
    var startInfo = new ProcessStartInfo("/bin/stty") { UseShellExecute = false };
    startInfo.ArgumentList.Add(argument);
    using var process = Process.Start(startInfo) ?? throw new IOException("stty did not start");
    if (!process.WaitForExit(5000))
    {
        process.Kill(entireProcessTree: true);
        throw new IOException("stty timed out");
    }
    if (process.ExitCode != 0)
        throw new IOException("stty failed");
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
