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

// The service is launched from <release>/session/drive. Trust the matching Files apphost only.
var executable = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)!.FullName;
var files = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", "..", "Applications", "Files", "Atomic.Files"));
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders(); // No local HTTP paths or auth data in the session log.
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
    options.ListenUnixSocket(socket, listener => listener.Use(next => async connection =>
    {
        if (connection.Features.Get<IConnectionSocketFeature>()?.Socket is not { } peer || !DrivePeer.IsFiles(peer, files))
        {
            connection.Abort();
            return;
        }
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
DriveEndpoints.Map(app, session, new GoogleDriveApi(http, session.GetAccessTokenAsync));
await app.StartAsync();
File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
_ = Task.Run(async () =>
{
    // The compositor owns the write end. Sign-out and compositor crashes both close it.
    using var parent = Console.OpenStandardInput();
    try { await parent.ReadAtLeastAsync(new byte[1], 1, false); }
    catch (IOException) { }
    app.Lifetime.StopApplication();
});
await app.WaitForShutdownAsync();
return 0;

internal static class DrivePeer
{
    internal static bool IsFiles(Socket socket, string expected)
    {
        var credentials = new byte[12];
        var length = credentials.Length;
        if (getsockopt(socket.Handle.ToInt32(), 1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, credentials, ref length) != 0 ||
            length != credentials.Length || BitConverter.ToUInt32(credentials, 4) != geteuid())
            return false;
        var pid = BitConverter.ToInt32(credentials, 0);
        if (pid <= 0)
            return false;
        try
        {
            return File.ResolveLinkTarget($"/proc/{pid}/exe", returnFinalTarget: true)?.FullName == expected;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int fd, int level, int option, byte[] value, ref int length);

    [DllImport("libc")]
    private static extern uint geteuid();
}
