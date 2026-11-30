using System.Net;
using System.Security.Cryptography;
using System.Text;
using Atomic.SmartHome.Models;
using Atomic.SmartHome.Services;
using Atomic.SmartHome.Services.Implementation;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

namespace Atomic.SmartHome;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var desktop = args is ["desktop"];
        if (!desktop && (args.Length == 0 || args is ["--help"] or ["help"]))
        {
            Console.WriteLine("smart-home list | on <device> [brightness] | off <device> | dim <device> <brightness> | check <job.json> | run <job.json>");
            return 0;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        var configDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "smart-home");
        builder.Configuration.AddJsonFile(Environment.GetEnvironmentVariable("SMART_HOME_CONFIG") ?? Path.Combine(configDirectory, "settings.json"), optional: false);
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
        builder.Services.AddSingleton<ISmartHomeService, SmartHomeService>();
        builder.Services.AddSingleton<IPowerControl, SmartHomePowerControl>();

        if (!desktop)
        {
            await using var host = builder.Build();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                return await SmartHomeCommand.RunAsync(args,
                    host.Services.GetRequiredService<ISmartHomeService>(), deadline.Token);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        var token = Environment.GetEnvironmentVariable("SMART_HOME_DESKTOP_TOKEN");
        if (token?.Length != 64)
        {
            Console.Error.WriteLine("Start the backend through Smart Home Desktop.");
            return 2;
        }
        var expectedToken = Encoding.UTF8.GetBytes(token);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });
        builder.Services.Configure<CastOptions>(builder.Configuration.GetSection("Cast"));
        builder.Services.AddSingleton<ICastService, CastService>();
        builder.Services.AddHostedService<SmartHomeHostedService>();
        builder.Services.AddSingleton<AutomationStore>();
        builder.Services.AddSingleton<AutomationEngine>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<AutomationEngine>());
        builder.Services.AddControllers();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var supplied = context.Request.Headers["X-Smart-Home-Desktop-Token"];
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
        Console.WriteLine($"SMART_HOME_DESKTOP_READY {address}");
        _ = Task.Run(async () =>
        {
            await Console.In.ReadToEndAsync();
            app.Lifetime.StopApplication();
        });
        await app.WaitForShutdownAsync();
        return 0;
    }
}
