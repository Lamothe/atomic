using System.Text.Json;
using Atomic.Drive;
using Atomic.Vault;

internal sealed record BrowserVaultKey(string Folder, string Passphrase);
internal sealed record BrowserVaultState(bool Configured);
internal sealed record BrowserVaultExchange(LoginRecord[]? Logins);

internal delegate Task<string?> VaultKeyringItem(string operation, string? input, CancellationToken cancellation);

internal sealed class BrowserVaultKeys(VaultKeyringItem current, VaultKeyringItem legacy)
{
    internal BrowserVaultKeys() : this(
        new SecretTool("atomic-browser", "vault-sync", "ATOMIC Browser — vault passphrase").RunAsync,
        new SecretTool("atomic-desktop", "browser-password-sync", "ATOMIC Desktop — Browser password sync").RunAsync)
    {
    }

    internal async Task<BrowserVaultKey?> LoadAsync(CancellationToken cancellation)
    {
        var saved = await current("lookup", null, cancellation);
        if (saved is not null) return Read(saved);
        var retired = await legacy("lookup", null, cancellation);
        if (retired is null) return null;
        // Move the previous installation's passphrase locally. It never enters preferences or the Drive protocol.
        var key = Read(retired);
        await SaveAsync(key, cancellation);
        var persisted = await current("lookup", null, cancellation);
        if (persisted is null || Read(persisted) != key)
            throw new InvalidOperationException("Browser could not verify the vault passphrase in the system keyring.");
        try { await legacy("clear", null, cancellation); }
        catch (GoogleDriveException) { /* The verified Browser copy is already usable. */ }
        return key;
    }

    internal Task SaveAsync(BrowserVaultKey key, CancellationToken cancellation) =>
        current("store", JsonSerializer.Serialize(key, CloudVault.Json), cancellation);

    private static BrowserVaultKey Read(string value)
    {
        // CloudVault.Json accepts both the old Desktop key's casing and the Browser key's casing.
        var saved = JsonSerializer.Deserialize<BrowserVaultKey>(value, CloudVault.Json);
        if (saved is not { Folder.Length: > 0 and <= 256, Passphrase.Length: >= 12 and <= 256 })
            throw new InvalidOperationException("The saved Browser vault credential is invalid.");
        return saved;
    }
}

internal sealed class BrowserVaultSync(DesktopDriveClient drive, BrowserVaultKeys keys)
{
    internal async Task<BrowserVaultState> StateAsync(CancellationToken cancellation) =>
        new(await keys.LoadAsync(cancellation) is not null);

    internal async Task<BrowserVaultState> SetPassphraseAsync(string passphrase, CancellationToken cancellation)
    {
        if (passphrase.Length is < 12 or > 256)
            throw new InvalidOperationException("Use a vault passphrase of 12 to 256 characters.");
        var previous = await keys.LoadAsync(cancellation);
        var remote = await drive.ReadBrowserFileAsync(BrowserFileKind.Vault, previous?.Folder, cancellation);
        if (remote.Contents is not null)
        {
            using var snapshot = await Snapshot.CreateAsync(remote.Contents, cancellation);
            CloudVault.VerifyBrowserVault(snapshot.Path, passphrase);
        }
        await keys.SaveAsync(new BrowserVaultKey(remote.Folder, passphrase), cancellation);
        return new(true);
    }

    internal async Task<BrowserVaultExchange> ExchangeAsync(LoginRecord[] local, CancellationToken cancellation)
    {
        var key = await keys.LoadAsync(cancellation);
        if (key is null) return new(null);
        var remote = await drive.ReadBrowserFileAsync(BrowserFileKind.Vault, key.Folder, cancellation);
        using var snapshot = await Snapshot.CreateAsync(remote.Contents, cancellation);
        // Only this Browser process unlocks the snapshot. Desktop receives opaque ciphertext only.
        var merged = CloudVault.SyncBrowser(new CloudRequest(snapshot.Path, key.Passphrase, local));
        if (File.Exists(snapshot.Filename))
        {
            if (new FileInfo(snapshot.Filename).Length > DriveProtocol.MaxVaultBytes)
                throw new InvalidOperationException("The encrypted Browser vault is too large to sync.");
            var encrypted = await File.ReadAllBytesAsync(snapshot.Filename, cancellation);
            if (remote.Contents is null || !encrypted.AsSpan().SequenceEqual(remote.Contents))
                await drive.WriteBrowserFileAsync(BrowserFileKind.Vault, remote.Folder, remote.Revision, encrypted, cancellation);
        }
        return new(merged);
    }

    private sealed class Snapshot(DirectoryInfo directory) : IDisposable
    {
        public string Path => directory.FullName;
        public string Filename => System.IO.Path.Combine(Path, CloudVault.FileName);
        public void Dispose() => directory.Delete(recursive: true);

        internal static async Task<Snapshot> CreateAsync(byte[]? encrypted, CancellationToken cancellation)
        {
            var snapshot = new Snapshot(Directory.CreateTempSubdirectory("atomic-browser-vault-"));
            try
            {
                if (encrypted is not null)
                    await File.WriteAllBytesAsync(snapshot.Filename, encrypted, cancellation);
                return snapshot;
            }
            catch { snapshot.Dispose(); throw; }
        }
    }
}
