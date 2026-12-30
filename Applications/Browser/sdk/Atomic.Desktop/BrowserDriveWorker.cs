using System.Text.Json;
using Atomic.Drive;
using Atomic.Vault;

internal static class BrowserDriveWorker
{
    private sealed record Request(string Operation, string? Folder, string? Revision, byte[]? Contents,
        LoginRecord[]? Local);

    internal static async Task<int> RunAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
            var cancellation = deadline.Token;
            var input = await Console.In.ReadLineAsync(cancellation);
            var request = JsonSerializer.Deserialize<Request>(input ?? "null", CloudVault.Json);
            using var drive = new DesktopDriveClient();
            object response = request switch
            {
                { Operation: "read-rules" } =>
                    await drive.ReadBrowserFileAsync(BrowserFileKind.Rules, request.Folder, cancellation),
                { Operation: "write-rules", Folder: { } folder,
                    Contents: { Length: > 0 and <= DriveProtocol.MaxSiteRuleBytes } contents } =>
                    new { revision = await drive.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, request.Revision, contents, cancellation) },
                { Operation: "password-policy" } =>
                    await drive.GetPasswordPolicyAsync(cancellation, browser: true),
                { Operation: "exchange-passwords", Local: { } logins } =>
                    await drive.ExchangePasswordsAsync(logins, cancellation),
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
