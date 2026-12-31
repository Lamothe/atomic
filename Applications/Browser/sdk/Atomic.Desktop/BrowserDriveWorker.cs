using System.Text.Json;
using Atomic.Drive;
using Atomic.Vault;

internal static class BrowserDriveWorker
{
    private sealed record Request(string Operation, string? Folder, string? Revision, byte[]? Contents,
        LoginRecord[]? Local, string? Passphrase);

    internal static async Task<int> RunAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
            var cancellation = deadline.Token;
            var input = await Console.In.ReadLineAsync(cancellation);
            var request = JsonSerializer.Deserialize<Request>(input ?? "null", CloudVault.Json);
            using var drive = new DesktopDriveClient();
            var vault = new BrowserVaultSync(drive, new BrowserVaultKeys());
            object response = request switch
            {
                { Operation: "read-rules" } =>
                    await drive.ReadBrowserFileAsync(BrowserFileKind.Rules, request.Folder, cancellation),
                { Operation: "write-rules", Folder: { } folder,
                    Contents: { Length: > 0 and <= DriveProtocol.MaxSiteRuleBytes } contents } =>
                    new { revision = await drive.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, request.Revision, contents, cancellation) },
                { Operation: "vault-state" } => await vault.StateAsync(cancellation),
                { Operation: "vault-passphrase", Passphrase: { } passphrase } => await vault.SetPassphraseAsync(passphrase, cancellation),
                { Operation: "exchange-passwords", Local: { } logins } => await vault.ExchangeAsync(logins, cancellation),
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
}
