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
            var target = await DriveApplicationFiles.FindFolderAsync(google, FolderName, folder, cancellation);
            var replicas = (await google.ListAsync(target.Id, cancellation))
                .Where(entry => IsReplica(entry.Name) && entry.IsAppAuthorised).GroupBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(group => DriveApplicationFiles.FindFile(group.ToArray(), group.Key)!).Select(file => new DriveBookmarkReplica(file.Id, file.Name, file.Version)).ToArray();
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

    private async Task<(GoogleDriveEntry Parent, GoogleDriveEntry? File)> LocateReplicaAsync(string folder, string name,
        CancellationToken cancellation)
    {
        if (!IsReplica(name))
            throw new GoogleDriveException("The bookmark sync file name is invalid.");
        var parent = await DriveApplicationFiles.FindFolderAsync(google, FolderName, folder, cancellation);
        var file = DriveApplicationFiles.FindFile(await google.ListAsync(parent.Id, cancellation, name), name);
        return (parent, file);
    }

    private static bool IsReplica(string name) => name.Length == 41 && name.EndsWith(".json", StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(0, 36), "D", out var device) && device.ToString("D") + ".json" == name;
}
