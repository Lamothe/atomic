using System.Net;
using System.Security.Cryptography;
using System.Text;
using Atomic.Videos.Models;
using Atomic.Videos.Services;
using Atomic.Videos.Services.Implementation;
using Microsoft.Extensions.FileProviders;

namespace Atomic.Videos;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var token = Environment.GetEnvironmentVariable("ATOMIC_VIDEOS_TOKEN")
            ?? throw new InvalidOperationException("Launch the backend through ATOMIC Videos.");
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var rendererPath = Environment.GetEnvironmentVariable("ATOMIC_VIDEOS_RENDERER")
            ?? throw new InvalidOperationException("The renderer path is required.");

        var builder = WebApplication.CreateBuilder(args);
        var localConfig = Environment.GetEnvironmentVariable("ATOMIC_VIDEOS_CONFIG_DIR")
            ?? builder.Environment.ContentRootPath;
        builder.Configuration.AddJsonFile(Path.Combine(localConfig, "settings.local.json"), optional: true);
        builder.Configuration.AddEnvironmentVariables("ATOMIC_VIDEOS_");
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.Configure<VideoOptions>(builder.Configuration.GetSection("Video"));
        builder.Services.AddControllers();
        builder.Services.AddHttpClient<ITmdbService, TmdbService>().RemoveAllLoggers();
        builder.Services.AddSingleton<IVideoPathResolver, VideoPathResolver>();
        builder.Services.AddSingleton<OpenedVideoFiles>();
        builder.Services.AddSingleton<IProbeService, ProbeService>();
        builder.Services.AddSingleton<IStreamSessionStore, StreamSessionStore>();
        builder.Services.AddSingleton<IStreamService, StreamService>();
        builder.Services.AddSingleton<IMediaLibraryService, MediaLibraryService>();
        builder.Services.AddHostedService<StreamReaperService>();

        await using var app = builder.Build();
        using var renderer = new PhysicalFileProvider(rendererPath);
        app.Use(async (context, next) =>
        {
            var presented = Encoding.UTF8.GetBytes(context.Request.Headers["X-Atomic-Videos-Token"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(presented, tokenBytes))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; style-src 'self' 'unsafe-inline'; worker-src 'self' blob:; media-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
            await next();
        });
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = renderer });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = renderer });
        app.MapControllers();
        app.MapPost("/internal/open-file", (OpenFileRequest request, OpenedVideoFiles files, HttpContext context) =>
        {
            // This header is set only on direct requests from Electron's main
            // process, not on requests proxied from the sandboxed renderer.
            var presented = Encoding.UTF8.GetBytes(context.Request.Headers["X-Atomic-Videos-Open-Token"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(presented, tokenBytes))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrEmpty(request.Path) || !Path.IsPathFullyQualified(request.Path) || !File.Exists(request.Path))
                return Results.NotFound();
            return Results.Ok(new { id = files.Register(request.Path) });
        });
        app.MapGet("/api/history/atomic", () => ReadHistory("history.local.json"));
        app.MapGet("/api/history/atomic-mercury", () => ReadHistory("history.mercury.local.json"));

        IResult ReadHistory(string filename)
        {
            var path = Path.Combine(localConfig, filename);
            return File.Exists(path) ? Results.File(path, "application/json") : Results.NoContent();
        }

        var store = app.Services.GetRequiredService<IStreamSessionStore>();
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            foreach (var session in store.All())
                StreamLifecycle.Kill(store, session.Id, session, app.Logger);
        });

        await app.StartAsync();
        Console.WriteLine($"ATOMIC_VIDEOS_READY {app.Urls.Single()}");
        var shutdown = app.WaitForShutdownAsync();
        if (await Task.WhenAny(shutdown, Console.In.ReadLineAsync()) != shutdown)
            app.Lifetime.StopApplication();
        await shutdown;
    }

    private sealed record OpenFileRequest(string Path);
}
