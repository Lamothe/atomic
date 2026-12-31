using Microsoft.AspNetCore.Http.Features;

namespace Atomic.Drive;

// Browser can read/write only the rule registry here. Desktop manages the encrypted vault separately.
internal sealed class BrowserDrive(GoogleDriveApi google)
{
    internal GoogleDriveApi Google => google;
    internal const string FolderName = "ATOMIC Browser Sync";

    internal void Map(WebApplication app)
    {
        app.MapGet("/browser-sync/rules", async (HttpContext context, string? folder) =>
        {
            var cancellation = context.RequestAborted;
            var (parent, file) = await LocateAsync(folder, RulesName, cancellation);
            context.Response.Headers[DriveProtocol.BrowserFolderHeader] = parent.Id;
            if (file is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (file.Size > DriveProtocol.MaxSiteRuleBytes)
                throw new GoogleDriveException("The Browser sync file is too large.");
            context.Response.Headers[DriveProtocol.BrowserRevisionHeader] = Revision(file);
            context.Response.ContentType = "application/octet-stream";
            await google.DownloadAsync(file.Id, context.Response.Body, cancellation);
        });
        app.MapPut("/browser-sync/rules", async (HttpContext context, string folder, string? revision) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } size)
                size.MaxRequestBodySize = DriveProtocol.MaxSiteRuleBytes;
            if (context.Request.ContentLength is not > 0 || context.Request.ContentLength > DriveProtocol.MaxSiteRuleBytes)
                throw new GoogleDriveException("The Browser sync file has an invalid size.");
            var cancellation = context.RequestAborted;
            var (parent, file) = await LocateAsync(folder, RulesName, cancellation);
            if (Revision(file) != revision)
                throw new GoogleDriveException("The Browser sync file changed on Drive. Reload and try again.");
            var saved = await google.UploadAsync(parent.Id, RulesName, context.Request.Body, context.Request.ContentLength.Value,
                file?.Id, cancellation);
            context.Response.Headers[DriveProtocol.BrowserRevisionHeader] = Revision(saved);
            return Results.NoContent();
        });
    }

    private const string RulesName = "atomic-site-rules.json";

    internal static string? Revision(GoogleDriveEntry? file) => file is null ? null :
        file.Version is { Length: > 0 } ? $"{file.Id}:{file.Version}" :
        throw new GoogleDriveException("Google Drive did not return the Browser sync file version.");

    internal async Task<(GoogleDriveEntry Folder, GoogleDriveEntry? File)> LocateAsync(string? expectedFolder,
        string name, CancellationToken cancellation)
    {
        var folder = await DriveApplicationFiles.FindFolderAsync(google, FolderName, expectedFolder, cancellation);
        var file = DriveApplicationFiles.FindFile(await google.ListAsync(folder.Id, cancellation, name), name);
        return (folder, file);
    }
}
