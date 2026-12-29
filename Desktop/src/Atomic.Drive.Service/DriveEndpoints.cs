using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Atomic.Drive;

internal static class DriveEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, GoogleDriveSession session, GoogleDriveApi google,
        GoogleDriveSession browseSession, GoogleDriveApi browseApi)
    {
        // The two grants have separate queues. Files' read-only sign-in and
        // listings must not block Browser bookmark requests on the per-file grant.
        var limited = new SessionQueue(session);
        var browsing = new SessionQueue(browseSession);
        app.Use(async (context, next) =>
        {
            var cancellation = context.RequestAborted;
            var queue = context.Request.Path.StartsWithSegments("/browse") ? browsing : limited;
            try
            {
                await queue.RunAsync(() => next(context), cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (IsDriveError(error))
            {
                if (context.Response.HasStarted)
                    context.Abort();
                else
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new DriveFailure(Message(error)), cancellation);
                }
            }
        });

        MapReadEndpoints(app, "", session, google);
        MapReadEndpoints(app, "/browse", browseSession, browseApi);
        app.MapPost("/connect", (HttpContext context) => ConnectAsync(context, session, null));
        app.MapPost("/browse/connect", (HttpContext context, bool? reuseClient) => ConnectAsync(context, browseSession,
            reuseClient == true ? limited : null));
        app.MapPost("/folders", async (DriveFolder folder, CancellationToken cancellation) =>
        {
            await google.CreateFolderAsync(Id(folder.Parent), Name(folder.Name), cancellation);
            return Results.NoContent();
        });
        app.MapPost("/upload", async (HttpContext context, string parent, string name, string? replace) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit)
                limit.MaxRequestBodySize = null; // Stream the known-length body to Google without buffering.
            var length = context.Request.ContentLength ?? throw new GoogleDriveException("The upload has no file length.");
            await google.UploadAsync(Id(parent), Name(name), context.Request.Body, length, replace is null ? null : Id(replace), context.RequestAborted);
            return Results.NoContent();
        });
        app.MapPost("/probe", async (CancellationToken cancellation) =>
        {
            await ProbeAsync(google, cancellation);
            return Results.NoContent();
        });
    }

    private static void MapReadEndpoints(WebApplication app, string prefix, GoogleDriveSession session, GoogleDriveApi api)
    {
        app.MapGet(prefix + "/status", () => new DriveStatus(session.Connected));
        app.MapPost(prefix + "/disconnect", async (CancellationToken cancellation) =>
        {
            await session.DisconnectAsync(cancellation);
            return Results.NoContent();
        });
        app.MapGet(prefix + "/files", (string parent, CancellationToken cancellation) => api.ListAsync(Id(parent), cancellation));
        app.MapGet(prefix + "/files/{id}", async (HttpContext context, string id) =>
        {
            context.Response.ContentType = "application/octet-stream";
            await api.DownloadAsync(Id(id), context.Response.Body, context.RequestAborted);
        });
    }

    private static async Task ConnectAsync(HttpContext context, GoogleDriveSession session, SessionQueue? reuseClient)
    {
        var cancellation = context.RequestAborted;
        if (session.Connected)
            throw new GoogleDriveException("Disconnect before connecting a different Google account.");
        GoogleDriveClient client;
        if (reuseClient is not null)
        {
            GoogleDriveClient? saved = null;
            await reuseClient.RunAsync(() =>
            {
                saved = reuseClient.Session.OAuthClient;
                return Task.CompletedTask;
            }, cancellation);
            client = saved ?? throw new GoogleDriveException("No saved Desktop OAuth client is available. Choose the client JSON file instead.");
        }
        else
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit)
                limit.MaxRequestBodySize = DriveProtocol.MaxClientBytes;
            client = await GoogleDriveClient.ImportAsync(context.Request.Body, cancellation);
        }
        context.Response.ContentType = "application/x-ndjson";
        try
        {
            await session.ConnectAsync(client, uri => SendAsync(new DriveSignIn(Url: uri.AbsoluteUri)), cancellation);
            await SendAsync(new DriveSignIn(Connected: true));
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && IsDriveError(error))
        {
            await SendAsync(new DriveSignIn(Error: Message(error)));
        }

        async Task SendAsync(DriveSignIn step)
        {
            await context.Response.WriteAsync(JsonSerializer.Serialize(step, Json) + "\n", cancellation);
            await context.Response.Body.FlushAsync(cancellation);
        }
    }

    private sealed class SessionQueue(GoogleDriveSession session)
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool restored;
        public GoogleDriveSession Session => session;

        public async Task RunAsync(Func<Task> action, CancellationToken cancellation)
        {
            await gate.WaitAsync(cancellation);
            try
            {
                if (!restored)
                {
                    await session.RestoreAsync(cancellation);
                    restored = true;
                }
                await action();
            }
            finally { gate.Release(); }
        }
    }

    private static bool IsDriveError(Exception error) =>
        error is GoogleDriveException or HttpRequestException or IOException or JsonException or OperationCanceledException;

    private static async Task ProbeAsync(GoogleDriveApi google, CancellationToken cancellation)
    {
        var name = $"ATOMIC-Drive-test-{Guid.NewGuid():N}.txt";
        var fixture = "ATOMIC Desktop Google Drive test. No personal data.\n"u8.ToArray();
        using var input = new MemoryStream(fixture, writable: false);
        var file = await google.UploadAsync("root", name, input, fixture.Length, null, cancellation);
        try
        {
            using var download = new MemoryStream();
            await google.DownloadAsync(Id(file.Id), download, cancellation);
            if (!download.GetBuffer().AsSpan(0, checked((int)download.Length)).SequenceEqual(fixture))
                throw new GoogleDriveException("The downloaded test file did not match the upload.");
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await google.TrashTestFileAsync(Id(file.Id), cleanup.Token);
            }
            catch (Exception error) when (error is GoogleDriveException or HttpRequestException or IOException or OperationCanceledException)
            {
                throw new GoogleDriveException($"Could not move the test file to Trash. Look for {name} in My Drive.");
            }
        }
    }

    private static string Id(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? value : throw new GoogleDriveException("Invalid Google Drive file ID.");

    private static string Name(string? value) => value is { Length: > 0 and <= 512 } &&
        !value.Any(char.IsControl) ? value : throw new GoogleDriveException("Invalid Google Drive file name.");

    private static string Message(Exception error) => error switch
    {
        GoogleDriveException => error.Message,
        HttpRequestException => "Could not reach Google Drive. Check your connection and try again.",
        OperationCanceledException => "The operation timed out or was cancelled.",
        _ => "The Desktop Drive service could not complete the operation.",
    };
}
