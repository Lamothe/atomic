using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Atomic.Vault;

namespace Atomic.Desktop.Compositor.Vault;

/// <summary>
/// The Desktop vault gatekeeper: a Unix-socket service that only verified
/// ATOMIC application processes (see <see cref="SessionRegistry"/>) may
/// register with, and only releases vault entries that the application's
/// RPM-shipped capabilities allow. One JSON request per connection:
/// {op:register,appId} | {op:list} | {op:get,entryId}.
/// </summary>
internal sealed class VaultBroker : IDisposable
{
    private readonly string _socketPath;
    private VaultEntry[] _entries;
    private readonly string? _directory;
    private readonly byte[]? _masterKey;
    private readonly object _gate = new();
    private readonly VaultCapabilities _capabilities;
    private readonly IProcessInfo _processInfo;
    private readonly SessionRegistry _registry;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;

    internal VaultBroker(string socketPath, IReadOnlyList<VaultEntry> entries, VaultCapabilities capabilities,
        IProcessInfo? processInfo = null, Func<string, bool>? trustedExe = null,
        string? directory = null, byte[]? masterKey = null)
    {
        _socketPath = socketPath;
        _entries = entries.ToArray();
        _directory = directory;
        _masterKey = masterKey;
        _capabilities = capabilities;
        _processInfo = processInfo ?? new LinuxProcessInfo();
        _registry = new SessionRegistry(_processInfo, trustedExe);
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    }

    /// <summary>Starts the broker when ATOMIC_VAULT_PASSPHRASE is set in the
    /// session environment (login-greeter unlock replaces this later);
    /// otherwise returns null and Desktop runs without a vault.</summary>
    internal static VaultBroker? StartFromEnvironment()
    {
        var passphrase = Environment.GetEnvironmentVariable("ATOMIC_VAULT_PASSPHRASE");
        if (string.IsNullOrEmpty(passphrase))
            return null;
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtimeDir))
        {
            Console.Error.WriteLine("atomic: vault broker disabled (no XDG_RUNTIME_DIR)");
            return null;
        }
        var home = Environment.GetEnvironmentVariable("HOME") ?? "";
        string directory;
        VaultEntry[] entries;
        byte[]? masterKey = null;
        try
        {
            var drive = CloudVaultStorage.GoogleDriveRoot(home);
            directory = Environment.GetEnvironmentVariable("ATOMIC_VAULT_DIR")
                ?? (Directory.Exists(drive)
                    ? CloudVaultStorage.ResolveDirectory(home, drive)
                    : Path.Combine(home, ".local/share/atomic/vault"));
            masterKey = CloudVault.UnwrapMasterKey(directory, passphrase);
            entries = masterKey is null ? [] : CloudVault.ReadEntries(directory, masterKey);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"atomic: vault broker disabled ({error.Message})");
            if (masterKey is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(masterKey);
            return null;
        }
        var capabilitiesDir = Environment.GetEnvironmentVariable("ATOMIC_VAULT_CAPABILITIES")
            ?? "/usr/share/atomic/capabilities";
        var broker = new VaultBroker(Path.Combine(runtimeDir, "atomic-vault.sock"),
            entries, VaultCapabilities.Load(capabilitiesDir), directory: directory, masterKey: masterKey);
        broker.Start();
        Console.Error.WriteLine($"atomic: vault broker listening ({entries.Length} entries)");
        return broker;
    }

    internal string SocketPath => _socketPath;

    internal void Start()
    {
        if (File.Exists(_socketPath))
            File.Delete(_socketPath);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(16);
        _loop = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                var client = await _listener.AcceptAsync(_shutdown.Token);
                _ = Task.Run(async () =>
                {
                    try { await HandleConnection(client, GetPeerPid(client)); }
                    catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
                    {
                        Console.Error.WriteLine($"atomic: vault connection failed: {error.Message}");
                    }
                    finally { client.Dispose(); }
                });
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener closing during Dispose.
        }
    }

    private async Task HandleConnection(Socket client, int peerPid)
    {
        try
        {
            var request = await ReadLine(client);
            if (request is null)
                return;
            var response = HandleRequest(peerPid, request);
            await client.SendAsync(Encoding.UTF8.GetBytes(response + "\n"));
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // Client went away.
        }
    }

    internal string HandleRequest(int peerPid, string json)
    {
        lock (_gate)
        {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var op = root.GetProperty("op").GetString();
            return op switch
            {
                "register" => Register(peerPid, root.GetProperty("appId").GetString() ?? ""),
                "list" => List(peerPid),
                "get" => Get(peerPid, root.GetProperty("entryId").GetString() ?? ""),
                "put" => Put(peerPid, root),
                _ => Error("unknown operation"),
            };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Error("malformed request");
        }
        }
    }

    private string Put(int peerPid, JsonElement root)
    {
        if (_masterKey is null || _directory is null)
            return Error("vault is read-only in this broker session");
        if (!_registry.TryAuthorize(peerPid, out var registered, out var error))
            return Error(error);
        var entry = JsonSerializer.Deserialize<VaultEntry>(root.GetProperty("entry").GetRawText(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (entry is null || entry.Kind != VaultEntry.LoginKind)
            return Error("only logins can be written in this version");
        if (!entry.IsAccessibleTo(registered!.AppId) ||
            !_capabilities.Has(registered.AppId, "vault.logins.write"))
            return Error("not authorized for this entry");
        try
        {
            _entries = CloudVault.SyncEntriesWithMasterKey(_directory, _masterKey, [entry]);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Error(ex.Message);
        }
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true });
    }

    private string Register(int peerPid, string appId)
    {
        if (!_registry.TryRegister(peerPid, appId, out var registered, out var error))
            return Error(error);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["appId"] = registered!.AppId,
            ["sha256"] = registered.Sha256,
        });
    }

    private string List(int peerPid)
    {
        if (!_registry.TryAuthorize(peerPid, out var registered, out var error))
            return Error(error);
        var visible = _entries
            .Where(entry => Authorized(entry, registered!))
            .Select(entry => new Dictionary<string, object?>
            {
                ["id"] = entry.Id,
                ["kind"] = entry.Kind,
                ["origin"] = entry.Origin,
                ["username"] = entry.Username,
                ["allowedApps"] = entry.AllowedApps,
                ["updated"] = entry.Updated,
            });
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["entries"] = visible });
    }

    private string Get(int peerPid, string entryId)
    {
        if (!_registry.TryAuthorize(peerPid, out var registered, out var error))
            return Error(error);
        var entry = _entries.FirstOrDefault(candidate => candidate.Id == entryId);
        if (entry is null)
            return Error("entry not found");
        if (!Authorized(entry, registered!))
            return Error("not authorized for this entry");
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["value"] = entry.Password });
    }

    private bool Authorized(VaultEntry entry, RegisteredApp app) =>
        entry.IsAccessibleTo(app.AppId) &&
        _capabilities.Has(app.AppId, VaultCapabilities.RequiredFor(entry));

    private static string Error(string message) =>
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = message });

    private static async Task<string?> ReadLine(Socket client)
    {
        var buffer = new byte[64 * 1024];
        var text = new StringBuilder();
        while (text.Length < 64 * 1024)
        {
            var read = await client.ReceiveAsync(buffer, SocketFlags.None);
            if (read == 0)
                break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            var newline = text.ToString().IndexOf('\n');
            if (newline >= 0)
                return text.ToString()[..newline];
        }
        return text.Length == 0 ? null : text.ToString();
    }

    private static int GetPeerPid(Socket client)
    {
        var buffer = new byte[12];
        var length = buffer.Length;
        var result = getsockopt(client.Handle.ToInt32(), 1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, buffer, ref length);
        if (result != 0)
            throw new IOException($"could not read peer credentials (rc={result}, errno={Marshal.GetLastWin32Error()})");
        return BitConverter.ToInt32(buffer, 0);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int fd, int level, int option, byte[] outputBuffer, ref int length);

    public void Dispose()
    {
        _shutdown.Cancel();
        _listener.Dispose();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        if (File.Exists(_socketPath))
            File.Delete(_socketPath);
        _shutdown.Dispose();
        if (_masterKey is not null)
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_masterKey);
    }
}
