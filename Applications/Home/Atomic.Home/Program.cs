using System.Text.Json;
using Atomic.Scheduling;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Atomic.Home.Models;
using Atomic.Home.Services;
using Atomic.Home.Services.Implementation;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

namespace Atomic.Home;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var desktop = args is ["desktop"];
        if (args is ["scheduler-jobs"])
        {
            var jobs = new AutomationStore().Read().Where(rule => rule.Trigger == "time").Select(rule =>
                new Job(SchedulerJobs.Home(rule.Id), rule.Name, rule.Enabled, rule.Time, rule.Days));
            Console.WriteLine(JsonSerializer.Serialize(jobs, SchedulerJobs.Json));
            return 0;
        }
        if (!desktop && (args.Length == 0 || args is ["--help"] or ["help"]))
        {
            Console.WriteLine("atomic-home list | on <device> [brightness] | off <device> | dim <device> <brightness> | check <job.json> | run <job.json>");
            return 0;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        var configDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "atomic-home");
        var legacyConfigDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "smart-home");
        if (!Directory.Exists(configDirectory) && Directory.Exists(legacyConfigDirectory))
            Directory.Move(legacyConfigDirectory, configDirectory);
        builder.Configuration.AddJsonFile(Environment.GetEnvironmentVariable("ATOMIC_HOME_CONFIG") ?? Path.Combine(configDirectory, "settings.json"), optional: false);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<DirigeraOptions>(builder.Configuration.GetSection("Dirigera"));
        builder.Services.AddHttpClient("Dirigera", (services, client) =>
        {
            var hub = services.GetRequiredService<IOptions<DirigeraOptions>>().Value;
            var address = IPAddress.Parse(hub.Ip);
            client.BaseAddress = new UriBuilder("https", address.ToString(), 8443).Uri;
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            SslOptions = new()
            {
                // The paired Dirigera presents a self-signed certificate on the LAN.
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        });
        builder.Services.AddSingleton<IDirigeraHub, DirigeraHub>();
        builder.Services.AddSingleton<IHomeService, HomeService>();
        builder.Services.AddSingleton<IPowerControl, HomePowerControl>();
        builder.Services.AddSingleton<AutomationActions>();

        if (args is ["scheduler-run", var id])
        {
            var rule = new AutomationStore().Read().FirstOrDefault(rule => SchedulerJobs.Home(rule.Id) == id && rule.Trigger == "time");
            var result = JobResult.Blocked("The scheduled automation is disabled or no longer exists.");
            if (rule is { Enabled: true })
            {
                await using var host = builder.Build();
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                try { result = await host.Services.GetRequiredService<AutomationActions>().Run(rule, deadline.Token); }
                catch (OperationCanceledException) { result = JobResult.Failed("Home did not finish before the two-minute deadline."); }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
                { result = JobResult.Failed(e.Message); }
            }
            Console.WriteLine(JsonSerializer.Serialize(result, SchedulerJobs.Json));
            return result.Outcome == "Succeeded" ? 0 : 1;
        }

        if (!desktop)
        {
            await using var host = builder.Build();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                return await HomeCommand.RunAsync(args,
                    host.Services.GetRequiredService<IHomeService>(), deadline.Token);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        var token = Environment.GetEnvironmentVariable("ATOMIC_HOME_DESKTOP_TOKEN");
        if (token?.Length != 64)
        {
            Console.Error.WriteLine("Start the backend through ATOMIC Home.");
            return 2;
        }
        var expectedToken = Encoding.UTF8.GetBytes(token);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });
        builder.Services.AddHostedService<HomeHostedService>();
        builder.Services.AddSingleton<AutomationStore>();
        builder.Services.AddSingleton<AutomationEngine>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<AutomationEngine>());
        builder.Services.AddControllers();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var supplied = context.Request.Headers["X-Atomic-Home-Desktop-Token"];
            if (supplied.Count != 1 || !CryptographicOperations.FixedTimeEquals(expectedToken, Encoding.UTF8.GetBytes(supplied.ToString())))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context);
        });
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Console.WriteLine($"ATOMIC_HOME_DESKTOP_READY {address}");
        _ = Task.Run(async () =>
        {
            await Console.In.ReadToEndAsync();
            app.Lifetime.StopApplication();
        });
        await app.WaitForShutdownAsync();
        return 0;
    }
}
