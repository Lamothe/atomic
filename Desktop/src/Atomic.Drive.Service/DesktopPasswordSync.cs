using System.Text.Json;
using Atomic.Vault;
using Microsoft.AspNetCore.Http.Features;

namespace Atomic.Drive;

internal sealed record PasswordSyncSettings(string Folder, string Passphrase);

internal interface IPasswordSyncSettings
{
    Task<PasswordSyncSettings?> LoadAsync(CancellationToken cancellation);
    Task SaveAsync(PasswordSyncSettings settings, CancellationToken cancellation);
    Task ClearAsync(CancellationToken cancellation);
}

internal sealed class PasswordSyncKeyring : IPasswordSyncSettings
{
    private readonly SecretTool secrets = new("atomic-desktop", "browser-password-sync", "ATOMIC Desktop — Browser password sync");

    public async Task<PasswordSyncSettings?> LoadAsync(CancellationToken cancellation) =>
        await secrets.RunAsync("lookup", null, cancellation) is { } contents
            ? JsonSerializer.Deserialize<PasswordSyncSettings>(contents) : null;

    public Task SaveAsync(PasswordSyncSettings settings, CancellationToken cancellation) =>
        secrets.RunAsync("store", JsonSerializer.Serialize(settings), cancellation);

    public Task ClearAsync(CancellationToken cancellation) => secrets.RunAsync("clear", null, cancellation);
}

// Only Desktop's Files interface can configure the backend and vault credential. Browser receives
// the policy and its own login records over a verified local socket, never the credential.
internal sealed class DesktopPasswordSync(BrowserDrive storage, IPasswordSyncSettings settings)
{
    internal void Map(WebApplication app)
    {
        app.MapGet("/password-sync", PolicyAsync);
        app.MapGet("/browser-sync/password-policy", PolicyAsync);
        app.MapPut("/password-sync", async (DrivePasswordSetup setup, CancellationToken cancellation) =>
        {
            if (setup.Passphrase is not { Length: >= 12 and <= 256 } passphrase)
                throw new GoogleDriveException("Use a vault passphrase of 12 to 256 characters.");
            var (folder, file) = await storage.LocateAsync(null, CloudVault.FileName, cancellation);
            if (file is not null)
            {
                // Verify against the existing encrypted vault before replacing a working policy.
                using var snapshot = await OpenSnapshotAsync(file, cancellation);
                Verify(snapshot.FullName, passphrase);
            }
            await settings.SaveAsync(new PasswordSyncSettings(folder.Id, passphrase), cancellation);
            return Results.NoContent();
        });
        app.MapDelete("/password-sync", async (CancellationToken cancellation) =>
        {
            await settings.ClearAsync(cancellation);
            return Results.NoContent();
        });
        app.MapPost("/browser-sync/logins", async (HttpContext context) =>
        {
            var cancellation = context.RequestAborted;
            var policy = await settings.LoadAsync(cancellation);
            if (policy is null)
                return new DrivePasswordExchange(null);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit)
                limit.MaxRequestBodySize = DriveProtocol.MaxVaultBytes;
            var local = await context.Request.ReadFromJsonAsync<LoginRecord[]>(cancellation)
                ?? throw new GoogleDriveException("Browser did not send any login records.");
            if (local.Any(login => login is null))
                throw new GoogleDriveException("Browser sent an invalid login record.");
            return new DrivePasswordExchange(await ExchangeAsync(policy, local, cancellation));
        });
    }

    private async Task<DrivePasswordPolicy> PolicyAsync(CancellationToken cancellation) =>
        new(await settings.LoadAsync(cancellation) is not null);

    private async Task<LoginRecord[]> ExchangeAsync(PasswordSyncSettings policy, LoginRecord[] local, CancellationToken cancellation)
    {
        var (folder, file) = await storage.LocateAsync(policy.Folder, CloudVault.FileName, cancellation);
        using var snapshot = await OpenSnapshotAsync(file, cancellation);
        LoginRecord[] merged;
        try { merged = CloudVault.Sync(new CloudRequest(snapshot.FullName, policy.Passphrase, local)); }
        catch (InvalidOperationException error) { throw new GoogleDriveException(error.Message); }
        var filename = Path.Combine(snapshot.FullName, CloudVault.FileName);
        if (!File.Exists(filename))
            return merged;

        var info = new FileInfo(filename);
        if (info.Length > DriveProtocol.MaxVaultBytes)
            throw new GoogleDriveException("The encrypted vault is too large to sync.");
        var contents = await File.ReadAllBytesAsync(filename, cancellation);
        if (snapshot.Original is null || !contents.AsSpan().SequenceEqual(snapshot.Original))
        {
            var (_, latest) = await storage.LocateAsync(folder.Id, CloudVault.FileName, cancellation);
            if (BrowserDrive.Revision(latest) != BrowserDrive.Revision(file))
                throw new GoogleDriveException("The password vault changed on Drive. Desktop will try again.");
            using var source = new MemoryStream(contents, writable: false);
            await storage.Google.UploadAsync(folder.Id, CloudVault.FileName, source, contents.Length, file?.Id, cancellation);
        }
        return merged;
    }

    private static void Verify(string directory, string passphrase)
    {
        try { _ = CloudVault.ReadEntries(directory, passphrase); }
        catch (InvalidOperationException)
        {
            throw new GoogleDriveException("That passphrase could not open the existing vault on Drive. Use the original vault passphrase.");
        }
    }

    private async Task<Snapshot> OpenSnapshotAsync(GoogleDriveEntry? file, CancellationToken cancellation)
    {
        if (file?.Size > DriveProtocol.MaxVaultBytes)
            throw new GoogleDriveException("The encrypted vault is too large to sync.");
        var bytes = file is null ? null : await storage.Google.DownloadBoundedAsync(file.Id, DriveProtocol.MaxVaultBytes, cancellation);
        var snapshot = new Snapshot(Directory.CreateTempSubdirectory("atomic-desktop-vault-"), bytes);
        try
        {
            if (bytes is not null)
                await File.WriteAllBytesAsync(Path.Combine(snapshot.FullName, CloudVault.FileName), bytes, cancellation);
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    private sealed class Snapshot(DirectoryInfo directory, byte[]? original) : IDisposable
    {
        public string FullName => directory.FullName;
        public byte[]? Original => original;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
