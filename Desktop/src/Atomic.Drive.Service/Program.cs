using System.Net.Sockets;
using System.Runtime.InteropServices;
using Atomic.Drive;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

if (!OperatingSystem.IsLinux() || DriveProtocol.SocketPath() is not { } socket ||
    !Directory.Exists(Path.GetDirectoryName(socket)) ||
    (File.GetUnixFileMode(Path.GetDirectoryName(socket)!) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
{
    Console.Error.WriteLine("atomic-drive: a private ATOMIC runtime directory is required");
    return 1;
}

using var ownership = new FileStream(socket + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
try { ownership.Lock(0, 1); }
catch (IOException) { return 1; }
File.Delete(socket);

// Resolve the actual worker path rather than the launcher or current symlink.
var executable = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)!.FullName;
var (files, browser) = DrivePeer.ApplicationPaths(executable);
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders(); // No local HTTP paths or auth data in the session log.
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
    options.ListenUnixSocket(socket, listener => listener.Use(next => async connection =>
    {
        var access = connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } peer
            ? DrivePeer.Classify(peer, files, browser) : null;
        if (access is null)
        {
            connection.Abort();
            return;
        }
        connection.Features.Set(access);
        await next(connection);
    }));
});
using var http = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    ConnectTimeout = TimeSpan.FromSeconds(15),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
}) { Timeout = TimeSpan.FromHours(1) };
var session = new GoogleDriveSession(http, new GoogleDriveKeyring());
await using var app = builder.Build();
var google = new GoogleDriveApi(http, session.GetAccessTokenAsync);
var drain = new DriveRequestDrain();
app.Use(DrivePeer.RestrictAsync);
app.Use(drain.InvokeAsync);
DriveEndpoints.Map(app, session, google);
new BookmarkDrive(google).Map(app);
var browserDrive = new BrowserDrive(google);
browserDrive.Map(app);
new DesktopPasswordSync(browserDrive, new PasswordSyncKeyring()).Map(app);
await app.StartAsync();
File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
_ = Task.Run(async () =>
{
    // The compositor owns the lifetime pipe. EOF still means session exit.
    try
    {
        while (await Console.In.ReadLineAsync() is { } command)
            if (command == "reload")
                _ = StopWhenIdleAsync();
    }
    catch (IOException) { }
    finally { app.Lifetime.StopApplication(); }
});

async Task StopWhenIdleAsync()
{
    await drain.BeginAsync();
    app.Lifetime.StopApplication();
}

await app.WaitForShutdownAsync();
return 0;

internal static class DrivePeer
{
    internal sealed record Access(bool BrowserOnly);

    internal static (string Files, string Browser) ApplicationPaths(string workerPath)
    {
        const string rpmRoot = "/usr/lib/atomic-suite/";
        var release = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(workerPath)!, "..", ".."));
        var split = release.StartsWith(rpmRoot + "releases/atomic-desktop-", StringComparison.Ordinal);
        var filesRoot = split ? rpmRoot + "apps/atomic-files" : release;
        var browserRoot = split ? rpmRoot + "apps/atomic-browser" : release;
        // Exact apphost paths in the root-owned RPM tree, or the matching source-install tree.
        return (Path.Combine(filesRoot, "Applications", "Files", "Atomic.Files"),
            Path.Combine(browserRoot, "Applications", "Browser", "sdk", "Atomic.Desktop", "bin", "Release", "net10.0", "Atomic.Desktop"));
    }

    internal static Task RestrictAsync(HttpContext context, RequestDelegate next)
    {
        var browserEndpoint = context.Request.Path.StartsWithSegments("/bookmarks") ||
            context.Request.Path.StartsWithSegments("/browser-sync");
        if (context.Features.Get<Access>() is not { } access || access.BrowserOnly != browserEndpoint)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        return next(context);
    }

    internal static Access? Classify(Socket socket, string files, string browser)
    {
        var credentials = new byte[12];
        var length = credentials.Length;
        if (getsockopt(socket.Handle.ToInt32(), 1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, credentials, ref length) != 0 ||
            length != credentials.Length || BitConverter.ToUInt32(credentials, 4) != geteuid())
            return null;
        var pid = BitConverter.ToInt32(credentials, 0);
        if (pid <= 0)
            return null;
        try
        {
            var path = File.ResolveLinkTarget($"/proc/{pid}/exe", returnFinalTarget: true)?.FullName;
            if (path == files) return new Access(BrowserOnly: false);
            if (path == browser) return new Access(BrowserOnly: true);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int fd, int level, int option, byte[] value, ref int length);

    [DllImport("libc")]
    private static extern uint geteuid();
}
