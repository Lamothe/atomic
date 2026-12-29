using System.Text.Json;
using Atomic.Drive;

internal static class BookmarkDriveWorker
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Request(string Operation, string? Folder, string? Name, byte[]? Contents);

    internal static async Task<int> RunAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var cancellation = deadline.Token;
            var input = await Console.In.ReadLineAsync(cancellation);
            var request = JsonSerializer.Deserialize<Request>(input ?? "null", Json);
            using var drive = new DesktopDriveClient();
            object response = request switch
            {
                { Operation: "open" } => await drive.OpenBookmarksAsync(request.Folder, cancellation),
                { Operation: "read", Folder: { } folder, Name: { } name } =>
                    new { contents = await drive.ReadBookmarkAsync(folder, name, cancellation) },
                { Operation: "write", Folder: { } folder, Name: { } name,
                    Contents: { Length: > 0 and <= DriveProtocol.MaxBookmarkBytes } contents } =>
                    await WriteAsync(drive, folder, name, contents, cancellation),
                _ => throw new GoogleDriveException("The bookmark sync request is invalid."),
            };
            Console.WriteLine(JsonSerializer.Serialize(response, Json));
            return 0;
        }
        catch (Exception error) when (error is GoogleDriveException or JsonException or IOException or OperationCanceledException)
        {
            var message = error switch
            {
                GoogleDriveException => error.Message,
                OperationCanceledException => "Google Drive did not respond in time.",
                _ => "The Desktop Drive service could not complete bookmark sync.",
            };
            Console.WriteLine(JsonSerializer.Serialize(new { error = message }, Json));
            return 1;
        }
    }

    private static async Task<object> WriteAsync(DesktopDriveClient drive, string folder, string name, byte[] contents,
        CancellationToken cancellation)
    {
        await drive.WriteBookmarkAsync(folder, name, contents, cancellation);
        return new { ok = true };
    }
}
