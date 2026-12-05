using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;

namespace Atomic.AudioStudio.Backend;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        const string owner = "desktop";
        var token = Environment.GetEnvironmentVariable("AUDIO_STUDIO_TOKEN")
            ?? throw new InvalidOperationException("Start the backend through the ATOMIC Studio desktop app.");
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var stateDirectory = Environment.GetEnvironmentVariable("AUDIO_STUDIO_STATE")
            ?? throw new InvalidOperationException("No project directory was supplied.");
        var rendererDirectory = Environment.GetEnvironmentVariable("AUDIO_STUDIO_RENDERER")
            ?? throw new InvalidOperationException("No renderer directory was supplied.");

        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(new AudioStudioStore(stateDirectory));
        builder.Services.AddSingleton<NativeCapture>();
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(context.Request.Headers["X-Audio-Studio-Token"].ToString()), tokenBytes))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; media-src 'self' blob:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            try
            {
                await next();
            }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                var status = error switch
                {
                    CaptureException => StatusCodes.Status409Conflict,
                    AudioStudioRevisionException => StatusCodes.Status412PreconditionFailed,
                    AudioStudioSizeException => StatusCodes.Status413PayloadTooLarge,
                    BadHttpRequestException badRequest => badRequest.StatusCode,
                    KeyNotFoundException => StatusCodes.Status404NotFound,
                    ArgumentException or JsonException => StatusCodes.Status400BadRequest,
                    _ => StatusCodes.Status500InternalServerError
                };
                if (status == 500)
                {
                    app.Logger.LogError(error, "ATOMIC Studio request failed");
                }
                context.Response.StatusCode = status;
                if (error is CaptureException) await context.Response.WriteAsJsonAsync(new { message = error.Message });
            }
        });

        using var renderer = new PhysicalFileProvider(rendererDirectory);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = renderer });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = renderer });

        var api = app.MapGroup("/api/audio-studio");
        api.MapGet("/capture/sources", (NativeCapture capture, CancellationToken ct) => capture.SourcesAsync(ct));
        api.MapGet("/capture/mixer", (CancellationToken ct) => CaptureMixer.ReadAsync(ct));
        api.MapPut("/capture/mixer/route", async (CaptureRoute route, CancellationToken ct) =>
        {
            await CaptureMixer.SetRouteAsync(route, ct);
            return Results.NoContent();
        });
        api.MapPut("/capture/mixer/gain", async (CaptureGain gain, CancellationToken ct) =>
        {
            await CaptureMixer.SetGainAsync(gain, ct);
            return Results.NoContent();
        });
        api.MapGet("/capture/monitor", (string source, int rate, NativeCapture capture, HttpContext context) =>
            capture.MonitorAsync(source, rate, context.Response, context.RequestAborted));
        api.MapPost("/capture", async (CaptureRequest request, NativeCapture capture, CancellationToken ct) =>
            Results.Ok(new { id = await capture.StartAsync(owner, request, ct) }));
        api.MapGet("/capture/{id:guid}", (Guid id, NativeCapture capture) => Results.Ok(new { finished = capture.IsFinished(id) }));
        api.MapPost("/capture/{id:guid}/stop", (Guid id, NativeCapture capture) => capture.StopAsync(id));

        api.MapGet("/projects", (AudioStudioStore store, CancellationToken ct) => store.ListAsync(owner, ct));
        api.MapGet("/projects/{id:guid}", async (Guid id, HttpContext context, AudioStudioStore store, CancellationToken ct) =>
        {
            var saved = await store.ReadWithRevisionAsync(owner, id, ct);
            context.Response.Headers.ETag = saved.ETag;
            return Results.Ok(saved.Project);
        });
        api.MapPut("/projects/{id:guid}", async (Guid id, HttpContext context, AudioStudioStore store, CancellationToken ct) =>
        {
            var request = context.Request;
            if (!request.HasJsonContentType())
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = AudioStudioStore.MaxManifestBytes;
            var project = await request.ReadFromJsonAsync<AudioStudioProject>(ct)
                ?? throw new ArgumentException("An audio project manifest is required.");
            var match = request.Headers.IfMatch.ToString();
            var noneMatch = request.Headers.IfNoneMatch.ToString();
            if (noneMatch.Length > 0 && (noneMatch != "*" || match.Length > 0))
            {
                throw new AudioStudioRevisionException();
            }
            context.Response.Headers.ETag = await store.SaveAsync(owner, id, project,
                match.Length == 0 ? null : match, noneMatch == "*", ct);
            return Results.Ok(project);
        });
        api.MapPost("/assets", async (HttpContext context, AudioStudioStore store, CancellationToken ct) =>
        {
            var request = context.Request;
            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "audio/wav", StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = AudioStudioStore.MaxAssetBytes;
            return Results.Ok(new { id = await store.AddAssetAsync(owner, request.Body, ct) });
        });
        api.MapGet("/assets/{id:guid}", (Guid id, AudioStudioStore store) =>
            Results.File(store.AssetPath(owner, id), "audio/wav", enableRangeProcessing: true));

        await app.StartAsync();
        Console.WriteLine($"AUDIO_STUDIO_READY {app.Urls.Single()}");
        // Electron owns this process. A closed stdin also covers an unexpected exit.
        _ = Task.Run(async () =>
        {
            await Console.In.ReadLineAsync();
            app.Lifetime.StopApplication();
        });
        await app.WaitForShutdownAsync();
    }
}
