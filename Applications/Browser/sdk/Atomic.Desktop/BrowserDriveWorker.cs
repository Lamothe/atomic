using System.Text.Json;
using Atomic.Drive;
using Atomic.Vault;

internal static class BrowserDriveWorker
{
    private sealed record Request(string Operation, string? Folder, string? Revision, byte[]? Contents,
        string? Passphrase, LoginRecord[]? Local, string? File);

    internal static async Task<int> RunAsync(string command)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
            var cancellation = deadline.Token;
            var input = await Console.In.ReadLineAsync(cancellation);
            var request = JsonSerializer.Deserialize<Request>(input ?? "null", CloudVault.Json);
            using var drive = new DesktopDriveClient();
            object response = (command, request) switch
            {
                ("browser-drive", { Operation: "read-rules" }) =>
                    await drive.ReadBrowserFileAsync(BrowserFileKind.Rules, request.Folder, cancellation),
                ("browser-drive", { Operation: "write-rules", Folder: { } folder,
                    Contents: { Length: > 0 and <= DriveProtocol.MaxSiteRuleBytes } contents }) =>
                    new { revision = await drive.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, request.Revision, contents, cancellation) },
                ("browser-drive", { Operation: "sync-vault", Passphrase: { }, Local: { } }) =>
                    await SyncVaultAsync(drive, request, cancellation),
                ("import-vault", { File: { } file, Passphrase: { } passphrase }) =>
                    await ImportVaultAsync(file, passphrase, cancellation),
                _ => throw new InvalidOperationException("The Browser sync request is invalid."),
            };
            Console.WriteLine(JsonSerializer.Serialize(response, CloudVault.Json));
            return 0;
        }
        catch (Exception error) when (error is GoogleDriveException or InvalidOperationException or JsonException or
            IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            var message = error switch
            {
                GoogleDriveException or InvalidOperationException => error.Message,
                OperationCanceledException => "The vault or Desktop Drive service did not respond in time.",
                _ => "Browser could not access the sync file.",
            };
            Console.WriteLine(JsonSerializer.Serialize(new { error = message }, CloudVault.Json));
            return 1;
        }
    }

    private static async Task<object> SyncVaultAsync(DesktopDriveClient drive, Request request, CancellationToken cancellation)
    {
        var remote = await drive.ReadBrowserFileAsync(BrowserFileKind.Vault, request.Folder, cancellation);
        // The existing vault library only sees a private copy of the encrypted envelope. The
        // passphrase and decrypted logins never leave the Browser app and its own worker.
        var temporary = Directory.CreateTempSubdirectory("atomic-browser-vault-");
        try
        {
            var filename = Path.Combine(temporary.FullName, CloudVault.FileName);
            if (remote.Contents is not null)
                await File.WriteAllBytesAsync(filename, remote.Contents, cancellation);
            var local = CloudVault.Sync(new CloudRequest(temporary.FullName, request.Passphrase!, request.Local!));
            if (File.Exists(filename))
            {
                var contents = await File.ReadAllBytesAsync(filename, cancellation);
                if (contents.Length > DriveProtocol.MaxVaultBytes)
                    throw new InvalidOperationException("The encrypted vault is too large to sync.");
                if (remote.Contents is null || !contents.AsSpan().SequenceEqual(remote.Contents))
                    await drive.WriteBrowserFileAsync(BrowserFileKind.Vault, remote.Folder, remote.Revision, contents, cancellation);
            }
            return new { local, folder = remote.Folder };
        }
        finally { temporary.Delete(recursive: true); }
    }

    private static async Task<object> ImportVaultAsync(string file, string passphrase, CancellationToken cancellation)
    {
        await using var input = File.OpenRead(file);
        var length = input.Length;
        if (length is <= 0 or > DriveProtocol.MaxVaultBytes)
            throw new InvalidOperationException("Choose an encrypted ATOMIC vault under 32 MB.");
        var contents = new byte[(int)length];
        await input.ReadExactlyAsync(contents, cancellation);
        var temporary = Directory.CreateTempSubdirectory("atomic-browser-import-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(temporary.FullName, CloudVault.FileName), contents, cancellation);
            var local = CloudVault.ReadEntries(temporary.FullName, passphrase)
                .Where(entry => entry.Kind == VaultEntry.LoginKind && entry.IsAccessibleTo(CloudVault.BrowserAppId))
                .Select(entry => new LoginRecord(entry.Origin, entry.Username, entry.Password, entry.Updated)).ToArray();
            return new { local };
        }
        finally { temporary.Delete(recursive: true); }
    }
}
