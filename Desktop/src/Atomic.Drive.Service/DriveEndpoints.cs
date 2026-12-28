using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Atomic.Drive;

internal static class DriveEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, GoogleDriveSession session, GoogleDriveApi google)
    {
        // The queue prevents concurrent sign-ins, disconnects and refreshes from racing the shared grant.
        var gate = new SemaphoreSlim(1, 1);
        var restored = false;
        app.Use(async (context, next) =>
        {
            var cancellation = context.RequestAborted;
            await gate.WaitAsync(cancellation);
            try
            {
                if (!restored)
                {
                    await session.RestoreAsync(cancellation);
                    restored = true;
                }
                await next(context);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is GoogleDriveException or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                if (context.Response.HasStarted)
                    context.Abort();
                else
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new DriveFailure(Message(error)), cancellation);
                }
            }
            finally { gate.Release(); }
        });

        app.MapGet("/status", () => new DriveStatus(session.Connected));
        app.MapPost("/connect", async (HttpContext context) =>
        {
            var cancellation = context.RequestAborted;
            if (session.Connected)
                throw new GoogleDriveException("Disconnect before connecting a different Google account.");
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit)
                limit.MaxRequestBodySize = DriveProtocol.MaxClientBytes;
            var client = await GoogleDriveClient.ImportAsync(context.Request.Body, cancellation);
            context.Response.ContentType = "application/x-ndjson";
            try
            {
                await session.ConnectAsync(client, uri => SendAsync(new DriveSignIn(Url: uri.AbsoluteUri)), cancellation);
                await SendAsync(new DriveSignIn(Connected: true));
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                error is GoogleDriveException or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                await SendAsync(new DriveSignIn(Error: Message(error)));
            }

            async Task SendAsync(DriveSignIn step)
            {
                await context.Response.WriteAsync(JsonSerializer.Serialize(step, Json) + "\n", cancellation);
                await context.Response.Body.FlushAsync(cancellation);
            }
        });
        app.MapPost("/disconnect", async (CancellationToken cancellation) =>
        {
            await session.DisconnectAsync(cancellation);
            return Results.NoContent();
        });
        app.MapGet("/files", (string parent, CancellationToken cancellation) => google.ListAsync(Id(parent), cancellation));
        app.MapGet("/files/{id}", async (HttpContext context, string id) =>
        {
            context.Response.ContentType = "application/octet-stream";
            await google.DownloadAsync(Id(id), context.Response.Body, context.RequestAborted);
        });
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
