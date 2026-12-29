using Microsoft.AspNetCore.Http.Features;

namespace Atomic.Drive;

// Keep the Browser's access separate from Files' general-purpose Drive operations.
internal sealed class BookmarkDrive(GoogleDriveApi google)
{
    internal const string FolderName = "ATOMIC Browser Bookmarks";

    internal void Map(WebApplication app)
    {
        app.MapPost("/bookmarks/open", async (string? folder, CancellationToken cancellation) =>
        {
            var target = await FindFolderAsync(folder, cancellation);
            var replicas = (await google.ListAsync(target.Id, cancellation))
                .Where(entry => IsReplica(entry.Name)).GroupBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(group => FindReplica(group)!).Select(file => new DriveBookmarkReplica(file.Id, file.Name, file.Version)).ToArray();
            return new DriveBookmarkSet(target.Id, replicas);
        });
        app.MapGet("/bookmarks/{name}", async (HttpContext context, string name, string folder) =>
        {
            var cancellation = context.RequestAborted;
            var (_, file) = await LocateReplicaAsync(folder, name, cancellation);
            if (file is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = "application/octet-stream";
            await google.DownloadAsync(file.Id, context.Response.Body, cancellation);
        });
        app.MapPut("/bookmarks/{name}", async (HttpContext context, string name, string folder) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit)
                limit.MaxRequestBodySize = DriveProtocol.MaxBookmarkBytes;
            if (context.Request.ContentLength is not (> 0 and <= DriveProtocol.MaxBookmarkBytes))
                throw new GoogleDriveException("The bookmark sync file has an invalid size.");
            var cancellation = context.RequestAborted;
            var (parent, file) = await LocateReplicaAsync(folder, name, cancellation);
            await google.UploadAsync(parent.Id, name, context.Request.Body, context.Request.ContentLength.Value, file?.Id, cancellation);
            return Results.NoContent();
        });
    }

    private async Task<GoogleDriveEntry> FindFolderAsync(string? expected, CancellationToken cancellation)
    {
        var entries = await google.ListAsync("root", cancellation, FolderName);
        if (entries.Length == 0 && expected is null)
        {
            await google.CreateFolderAsync("root", FolderName, cancellation);
            entries = await google.ListAsync("root", cancellation, FolderName);
        }
        if (entries.Length > 1)
            throw new GoogleDriveException($"More than one {FolderName} folder is visible. Keep only the intended folder in My Drive.");
        if (entries is not [{ IsFolder: true } entry] || (expected is not null && entry.Id != expected))
            throw new GoogleDriveException($"The original {FolderName} folder is unavailable. Check the Google account connected in ATOMIC Desktop.");
        return entry;
    }

    private async Task<(GoogleDriveEntry Parent, GoogleDriveEntry? File)> LocateReplicaAsync(string folder, string name,
        CancellationToken cancellation)
    {
        if (!IsReplica(name))
            throw new GoogleDriveException("The bookmark sync file name is invalid.");
        var parent = await FindFolderAsync(folder, cancellation);
        var file = FindReplica(await google.ListAsync(parent.Id, cancellation, name));
        return (parent, file);
    }

    private static GoogleDriveEntry? FindReplica(IEnumerable<GoogleDriveEntry> entries) => entries.Take(2).ToArray() switch
    {
        [] => null,
        [{ IsBinary: true } file] => file,
        _ => throw new GoogleDriveException("Google Drive contains a duplicate or unsupported bookmark sync file."),
    };

    private static bool IsReplica(string name) => name.Length == 41 && name.EndsWith(".json", StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(0, 36), "D", out var device) && device.ToString("D") + ".json" == name;
}
