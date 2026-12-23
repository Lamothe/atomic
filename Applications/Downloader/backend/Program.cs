using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.FileProviders;
using Atomic.Downloader.Models;
using Atomic.Downloader.Services;

namespace Atomic.Downloader;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var token = Environment.GetEnvironmentVariable("ATOMIC_DOWNLOADER_TOKEN");
        if (token is null || token.Length < 32)
            throw new InvalidOperationException("Launch the backend through ATOMIC Downloader.");
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var stateDirectory = Environment.GetEnvironmentVariable("ATOMIC_DOWNLOADER_STATE")
            ?? throw new InvalidOperationException("No ATOMIC Downloader state directory was supplied.");
        var rendererDirectory = Environment.GetEnvironmentVariable("ATOMIC_DOWNLOADER_RENDERER")
            ?? throw new InvalidOperationException("No renderer directory was supplied.");

        Directory.CreateDirectory(stateDirectory);
        var downloader = await TorrentEngineService.CreateAsync(stateDirectory, name =>
            Console.WriteLine($"ATOMIC_DOWNLOADER_COMPLETED {JsonSerializer.Serialize(name)}"));

        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(downloader);
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var presented = Encoding.UTF8.GetBytes(context.Request.Headers["X-Atomic-Downloader-Token"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(presented, tokenBytes))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "font-src 'self' data:; img-src 'self' data:; connect-src 'self'; " +
                "object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            try
            {
                await next();
            }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                var status = error switch
                {
                    KeyNotFoundException or FileNotFoundException => StatusCodes.Status404NotFound,
                    ArgumentException or JsonException or BadHttpRequestException => StatusCodes.Status400BadRequest,
                    InvalidOperationException => StatusCodes.Status409Conflict,
                    _ => StatusCodes.Status500InternalServerError
                };
                if (status == StatusCodes.Status500InternalServerError)
                    app.Logger.LogError(error, "ATOMIC Downloader request failed");
                await Results.Json(new { error = error.Message }, statusCode: status).ExecuteAsync(context);
            }
        });

        using var renderer = new PhysicalFileProvider(rendererDirectory);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = renderer });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = renderer });

        var api = app.MapGroup("/api");
        api.MapGet("/state", (TorrentEngineService service) => service.GetStateAsync());
        api.MapGet("/details/{id}", (string id, TorrentEngineService service) => service.GetDetailsAsync(id));
        api.MapPost("/torrents", async (AddTorrentRequest request, TorrentEngineService service) =>
            await service.AddAsync(request));
        api.MapPost("/torrents/{id}/start", (string id, TorrentEngineService service) => ChangeState(id, "start", service));
        api.MapPost("/torrents/{id}/pause", (string id, TorrentEngineService service) => ChangeState(id, "pause", service));
        api.MapPost("/torrents/{id}/stop", (string id, TorrentEngineService service) => ChangeState(id, "stop", service));
        api.MapPost("/torrents/{id}/recheck", (string id, TorrentEngineService service) => ChangeState(id, "recheck", service));
        api.MapPost("/all/start", (TorrentEngineService service) => service.SetAllAsync("start"));
        api.MapPost("/all/pause", (TorrentEngineService service) => service.SetAllAsync("pause"));
        api.MapDelete("/torrents/{id}", async (string id, bool deleteData, TorrentEngineService service) =>
        {
            await service.RemoveAsync(id, deleteData);
            return Results.NoContent();
        });
        api.MapPut("/torrents/{id}/files", (string id, FilePriorityRequest request, TorrentEngineService service) =>
            service.SetPriorityAsync(id, request));
        api.MapPut("/torrents/{id}/limits", (string id, TorrentLimitsRequest request, TorrentEngineService service) =>
            service.SetLimitsAsync(id, request));
        api.MapPost("/torrents/{id}/trackers", (string id, TrackerRequest request, TorrentEngineService service) =>
            service.AddTrackerAsync(id, request));
        api.MapPut("/settings", (PreferencesRequest request, TorrentEngineService service) =>
            service.UpdatePreferencesAsync(request));

        await app.StartAsync();
        Console.WriteLine($"ATOMIC_DOWNLOADER_READY {app.Urls.Single()}");
        var shutdown = app.WaitForShutdownAsync();
        if (await Task.WhenAny(shutdown, Console.In.ReadLineAsync()) != shutdown)
            app.Lifetime.StopApplication();
        await shutdown;
        await downloader.DisposeAsync();
    }

    private static async Task ChangeState(string id, string action, TorrentEngineService service)
    {
        await service.SetStateAsync(id, action);
    }
}
