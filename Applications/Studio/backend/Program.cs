using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;

namespace Atomic.Studio;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        const string owner = "desktop";
        var token = Environment.GetEnvironmentVariable("ATOMIC_STUDIO_TOKEN")
            ?? throw new InvalidOperationException("Start the backend through the ATOMIC Studio desktop app.");
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var stateDirectory = Environment.GetEnvironmentVariable("ATOMIC_STUDIO_STATE")
            ?? throw new InvalidOperationException("No project directory was supplied.");
        var rendererDirectory = Environment.GetEnvironmentVariable("ATOMIC_STUDIO_RENDERER")
            ?? throw new InvalidOperationException("No renderer directory was supplied.");

        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(new StudioStore(stateDirectory));
        var captureDirectory = Directory.CreateTempSubdirectory("atomic-studio-captures-");
        var captureStore = new StudioStore(captureDirectory.FullName);
        builder.Services.AddSingleton(services => new NativeCapture(captureStore, services.GetRequiredService<IHostApplicationLifetime>()));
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
                    CaptureException or StudioFileChangedException => StatusCodes.Status409Conflict,
                    StudioSizeException => StatusCodes.Status413PayloadTooLarge,
                    BadHttpRequestException badRequest => badRequest.StatusCode,
                    KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException => StatusCodes.Status404NotFound,
                    ArgumentException or JsonException or InvalidDataException or FormatException or EndOfStreamException => StatusCodes.Status400BadRequest,
                    _ => StatusCodes.Status500InternalServerError
                };
                if (status == 500)
                {
                    app.Logger.LogError(error, "ATOMIC Studio request failed");
                }
                context.Response.StatusCode = status;
                if (error is CaptureException || context.Request.Path.StartsWithSegments("/studio-file"))
                {
                    var message = error switch
                    {
                        StudioSizeException => "This project exceeds ATOMIC Studio’s file size limits.",
                        JsonException or EndOfStreamException or InvalidDataException => "This is not a complete ATOMIC Studio project file.",
                        UnauthorizedAccessException => "The selected project file is not accessible.",
                        _ when status != 500 => error.Message,
                        _ => "The project file could not be read or written. Check permissions and available disk space."
                    };
                    await context.Response.WriteAsJsonAsync(new { message });
                }
            }
        });

        using var renderer = new PhysicalFileProvider(rendererDirectory);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = renderer });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = renderer });

        var api = app.MapGroup("/api/atomic-studio");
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

        api.MapGet("/projects", (StudioStore store, CancellationToken ct) => store.ListAsync(owner, ct));
        api.MapGet("/projects/{id:guid}", (Guid id, StudioStore store, CancellationToken ct) => store.ReadAsync(owner, id, ct));
        api.MapGet("/assets/{id:guid}", (Guid id, StudioStore store) =>
        {
            string path;
            try { path = captureStore.AssetPath(owner, id); }
            catch (KeyNotFoundException) { path = store.AssetPath(owner, id); }
            return Results.File(path, "audio/wav", enableRangeProcessing: true);
        });

        // The desktop adds the selected path only for a native picker capability.
        app.MapGet("/studio-file", (HttpRequest request, CancellationToken ct) =>
            StudioProjectFile.ReadAsync(StudioProjectFile.SelectedPath(request), ct));
        app.MapGet("/studio-file/assets/{id:guid}", (Guid id, HttpContext context, CancellationToken ct) =>
            StudioProjectFile.WriteAssetAsync(StudioProjectFile.SelectedPath(context.Request), id, context.Response, ct));
        app.MapPut("/studio-file", async (HttpContext context, CancellationToken ct) =>
        {
            var path = StudioProjectFile.SelectedPath(context.Request);
            if (!context.Request.HasFormContentType) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = StudioProjectFile.MaxRequestBytes;
            var version = StudioProjectFile.Version(path);
            var form = await context.Request.ReadFormAsync(ct);
            await StudioProjectFile.SaveAsync(path, version, form.Files, ct);
            return Results.NoContent();
        });

        await app.StartAsync();
        Console.WriteLine($"ATOMIC_STUDIO_READY {app.Urls.Single()}");
        // Electron owns this process. A closed stdin also covers an unexpected exit.
        _ = Task.Run(async () =>
        {
            await Console.In.ReadLineAsync();
            app.Lifetime.StopApplication();
        });
        try { await app.WaitForShutdownAsync(); }
        finally { captureDirectory.Delete(recursive: true); }
    }
}
