using System.Text.Json;
using Atomic.Desktop.Compositor.Vault;
using Atomic.Vault;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>Broker logic against a fixture vault and fake processes:
/// registration binds a PID to its executable, and entry access needs
/// both the entry's app allow-list and the app's RPM capability.</summary>
public sealed class VaultBrokerTests : IDisposable
{
    private const string Phrase = "fixture-vault-passphrase-only";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"atomic-vault-{Guid.NewGuid():N}");
    private readonly FakeProcessInfo _processes = new();
    private readonly VaultBroker _broker;
    private readonly string _browserExe;
    private readonly string _terminalExe;
    private string _loginId = "";
    private string _secretId = "";
    private string _otherSecretId = "";

    public VaultBrokerTests()
    {
        Directory.CreateDirectory(_root);
        var vaultDir = Path.Combine(_root, "vault");
        Directory.CreateDirectory(vaultDir);
        var entries = CloudVault.SyncEntries(new VaultSyncRequest(vaultDir, Phrase,
        [
            new VaultEntry("", VaultEntry.LoginKind, "https://example.org", "alice", "login-password", 10, ["atomic-browser"]),
            new VaultEntry("", VaultEntry.SecretKind, "", "rpm-signing-passphrase", "s3cr3t-value", 20, ["atomic-terminal"]),
            new VaultEntry("", VaultEntry.SecretKind, "", "api-key", "api-value", 30, ["atomic-browser"]),
        ]));
        _loginId = entries.Single(e => e.Kind == VaultEntry.LoginKind).Id;
        _secretId = entries.Single(e => e.Username == "rpm-signing-passphrase").Id;
        _otherSecretId = entries.Single(e => e.Username == "api-key").Id;

        var caps = Path.Combine(_root, "capabilities");
        Directory.CreateDirectory(caps);
        File.WriteAllText(Path.Combine(caps, "atomic-browser.capabilities"), "vault.logins.read\n");
        File.WriteAllText(Path.Combine(caps, "atomic-terminal.capabilities"), "vault.secrets.rpm-signing-passphrase.read\n");

        _browserExe = MakeExe("Browser/browser-bin", "browser-fixture");
        _terminalExe = MakeExe("Terminal/terminal-bin", "terminal-fixture");
        _processes.Map(101, _browserExe);
        _processes.Map(102, _terminalExe);
        var loadedCaps = VaultCapabilities.Load(caps);
        var loadedEntries = CloudVault.ReadEntries(vaultDir, Phrase);
        _broker = new VaultBroker(Path.Combine(_root, "vault.sock"),
            loadedEntries, loadedCaps, _processes, _ => true);
    }

    public void Dispose()
    {
        _broker.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string MakeExe(string relative, string content)
    {
        var path = Path.Combine(_root, "payload", "Applications", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static JsonDocument Request(VaultBroker broker, int pid, string json) =>
        JsonDocument.Parse(broker.HandleRequest(pid, json));

    [Fact]
    public void RegisterThenListAndGetLogin()
    {
        using var registered = Request(_broker, 101, """{"op":"register","appId":"atomic-browser"}""");
        Assert.True(registered.RootElement.GetProperty("ok").GetBoolean());

        using var list = Request(_broker, 101, """{"op":"list"}""");
        var entries = list.RootElement.GetProperty("entries");
        Assert.Equal(1, entries.GetArrayLength());
        Assert.DoesNotContain(entries.EnumerateArray(), e => e.TryGetProperty("password", out _));

        using var get = Request(_broker, 101, $"{{\"op\":\"get\",\"entryId\":{JsonSerializer.Serialize(_loginId)}}}");
        Assert.Equal("login-password", get.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public void RegisterWithMismatchedAppIsDenied()
    {
        using var response = Request(_broker, 101, """{"op":"register","appId":"atomic-terminal"}""");
        Assert.False(response.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("does not belong", response.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void UnregisteredProcessIsDenied()
    {
        using var response = Request(_broker, 999, """{"op":"list"}""");
        Assert.False(response.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void SecretRequiresMatchingCapabilityAndAllowList()
    {
        using var registered = Request(_broker, 102, """{"op":"register","appId":"atomic-terminal"}""");
        Assert.True(registered.RootElement.GetProperty("ok").GetBoolean());

        using var secret = Request(_broker, 102, $"{{\"op\":\"get\",\"entryId\":{JsonSerializer.Serialize(_secretId)}}}");
        Assert.Equal("s3cr3t-value", secret.RootElement.GetProperty("value").GetString());

        using var login = Request(_broker, 102, $"{{\"op\":\"get\",\"entryId\":{JsonSerializer.Serialize(_loginId)}}}");
        Assert.False(login.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void SecretWithoutCapabilityIsDeniedEvenWhenAppAllowListed()
    {
        using var registered = Request(_broker, 101, """{"op":"register","appId":"atomic-browser"}""");
        Assert.True(registered.RootElement.GetProperty("ok").GetBoolean());

        using var get = Request(_broker, 101, $"{{\"op\":\"get\",\"entryId\":{JsonSerializer.Serialize(_otherSecretId)}}}");
        Assert.False(get.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void MasterKeyReadAfterRewrapToLoginCredential()
    {
        var vaultDir = Path.Combine(_root, "vault");
        CloudVault.Rewrap(vaultDir, Phrase, "login-password-fixture");
        Assert.Throws<InvalidOperationException>(() => CloudVault.ReadEntries(vaultDir, Phrase));

        var masterKey = CloudVault.UnwrapMasterKey(vaultDir, "login-password-fixture");
        Assert.NotNull(masterKey);
        try
        {
            var entries = CloudVault.ReadEntries(vaultDir, masterKey!);
            Assert.Contains(entries, e => e.Kind == VaultEntry.LoginKind && e.Password == "login-password");
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(masterKey!);
        }
        // Wrong credential cannot unwrap.
        Assert.Throws<InvalidOperationException>(() => CloudVault.UnwrapMasterKey(vaultDir, "wrong-login-credential"));
    }

    [Fact]
    public void PinSlotUnlocksAlongsidePasswordSlot()
    {
        var vaultDir = Path.Combine(_root, "vault");
        CloudVault.AddCredentialSlot(vaultDir, Phrase, "pin", "1234");

        var pinKey = CloudVault.UnwrapMasterKey(vaultDir, "1234");
        Assert.NotNull(pinKey);
        try
        {
            var entries = CloudVault.ReadEntries(vaultDir, pinKey!);
            Assert.Contains(entries, e => e.Kind == VaultEntry.LoginKind);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pinKey!);
        }

        // Rewrapping the password slot preserves the PIN slot.
        CloudVault.Rewrap(vaultDir, Phrase, "login-password-fixture");
        Assert.Throws<InvalidOperationException>(() => CloudVault.UnwrapMasterKey(vaultDir, Phrase));
        var pinKeyAfter = CloudVault.UnwrapMasterKey(vaultDir, "1234");
        Assert.NotNull(pinKeyAfter);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(pinKeyAfter!);
    }

    [Fact]
    public void PutLoginPersistsViaMasterKey()
    {
        var vaultDir = Path.Combine(_root, "vault");
        File.AppendAllText(Path.Combine(_root, "capabilities", "atomic-browser.capabilities"), "vault.logins.write\n");
        var masterKey = CloudVault.UnwrapMasterKey(vaultDir, Phrase);
        Assert.NotNull(masterKey);
        using var broker = new VaultBroker(Path.Combine(_root, "vault2.sock"),
            CloudVault.ReadEntries(vaultDir, masterKey!), VaultCapabilities.Load(Path.Combine(_root, "capabilities")),
            _processes, _ => true, directory: vaultDir, masterKey: masterKey);
        using var registered = Request(broker, 101, """{"op":"register","appId":"atomic-browser"}""");
        Assert.True(registered.RootElement.GetProperty("ok").GetBoolean());

        var putJson = JsonSerializer.Serialize(new
        {
            op = "put",
            entry = new
            {
                id = "",
                kind = "login",
                origin = "https://example.org",
                username = "alice",
                password = "changed-password",
                updated = 99,
                allowedApps = new[] { "atomic-browser" }
            }
        });
        using var put = Request(broker, 101, putJson);
        Assert.True(put.RootElement.GetProperty("ok").GetBoolean(), put.RootElement.GetRawText());

        using var get = Request(broker, 101,
            JsonSerializer.Serialize(new { op = "get", entryId = _loginId }));
        Assert.Equal("changed-password", get.RootElement.GetProperty("value").GetString());
        var persisted = CloudVault.ReadEntries(vaultDir, masterKey!);
        Assert.Contains(persisted, e => e.Id == _loginId && e.Password == "changed-password");
    }

    [Fact]
    public async Task SocketEndToEndWithRealPeerCredentials()
    {
        _processes.Map(Environment.ProcessId, _browserExe);
        _broker.Start();
        using var registered = await VaultClient.RegisterAsync(_broker.SocketPath, "atomic-browser");
        Assert.True(registered.RootElement.GetProperty("ok").GetBoolean());
        using var get = await VaultClient.GetAsync(_broker.SocketPath, _loginId);
        Assert.Equal("login-password", get.RootElement.GetProperty("value").GetString());
    }

    private sealed class FakeProcessInfo : IProcessInfo
    {
        private readonly Dictionary<int, string> _exeByPid = new();

        public void Map(int pid, string exePath) => _exeByPid[pid] = exePath;

        public string? GetExePath(int pid) => _exeByPid.TryGetValue(pid, out var exe) ? exe : null;

        public string[] GetCmdLine(int pid) => _exeByPid.TryGetValue(pid, out var exe) ? [exe] : [];

        public bool IsAlive(int pid) => _exeByPid.ContainsKey(pid);
    }
}
