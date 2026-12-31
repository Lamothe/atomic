using System.Text.Json;

namespace Atomic.Drive;

internal interface IGoogleDriveGrantStore
{
    Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation);
    Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation);
    Task ClearAsync(CancellationToken cancellation);
    Task<GoogleDriveClient?> LoadLegacyClientAsync(CancellationToken cancellation) => Task.FromResult<GoogleDriveClient?>(null);
}

internal sealed class GoogleDriveKeyring : IGoogleDriveGrantStore
{
    // Do not read a narrower refresh token as a full grant, or give a full token
    // to an earlier release. The old slots are consulted only for the client setup.
    private static readonly SecretTool full = new("atomic-files", "google-drive-full", "ATOMIC Desktop — Google Drive read and write");
    private static readonly SecretTool oldLimited = new("atomic-files", "google-drive", "ATOMIC Desktop — Google Drive");
    private static readonly SecretTool oldReadOnly = new("atomic-files", "google-drive-read-only", "ATOMIC Files — Google Drive read-only");

    public Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation) => LoadAsync(full, cancellation);

    public async Task<GoogleDriveClient?> LoadLegacyClientAsync(CancellationToken cancellation) =>
        (await LoadAsync(oldLimited, cancellation) ?? await LoadAsync(oldReadOnly, cancellation))?.Client;

    public Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation) =>
        full.RunAsync("store", JsonSerializer.Serialize(grant), cancellation);

    public async Task ClearAsync(CancellationToken cancellation)
    {
        await oldLimited.RunAsync("clear", null, cancellation);
        await oldReadOnly.RunAsync("clear", null, cancellation);
        await full.RunAsync("clear", null, cancellation);
    }

    private static async Task<GoogleDriveGrant?> LoadAsync(SecretTool item, CancellationToken cancellation) =>
        await item.RunAsync("lookup", null, cancellation) is { } result ? JsonSerializer.Deserialize<GoogleDriveGrant>(result) : null;
}
