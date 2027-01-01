using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class DriveServiceTests
{
    [Fact]
    public async Task SharedSessionSignsInAndTestsAFileWithoutExposingTheGrantToTheFrontend()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var root = Directory.CreateTempSubdirectory("atomic-dt-").FullName;
        var path = Path.Combine(root, "drive.sock");
        var clientFile = Path.Combine(root, "desktop.json");
        var destination = Path.Combine(root, "download.txt");
        var store = new GoogleDriveTests.MemoryGrantStore();
        var actions = new List<string>();
        byte[] content = [];
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("fixture-code", fields["code"]);
                Assert.Equal("fixture-secret", fields["client_secret"]);
                return Json(new { access_token = "fixture-access", refresh_token = "fixture-refresh", token_type = "Bearer",
                    scope = GoogleDriveSession.Scope, expires_in = 3600 });
            }
            Assert.Equal("www.googleapis.com", uri.Host);
            Assert.Equal("Bearer fixture-access", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/v3/files")
            {
                using var metadata = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var name = metadata.RootElement.GetProperty("name").GetString();
                var parent = metadata.RootElement.GetProperty("parents")[0].GetString();
                Assert.Equal(GoogleDriveEntry.FolderType, metadata.RootElement.GetProperty("mimeType").GetString());
                Assert.Equal("?fields=id", uri.Query);
                return Json(new { id = (parent, name) switch
                {
                    ("root", "Project") => "project-id",
                    ("project-id", "Nested") => "nested-id",
                    ("root", "Legacy") => "legacy-id",
                    _ => throw new InvalidOperationException("Unexpected folder creation."),
                } });
            }
            if (request.Method == HttpMethod.Post && uri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                using var metadata = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var name = metadata.RootElement.GetProperty("name").GetString();
                Assert.True(name == "chosen.txt" || name?.StartsWith("ATOMIC-Drive-test-", StringComparison.Ordinal) == true);
                actions.Add("start");
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=fixture");
                return response;
            }
            if (request.Method == HttpMethod.Put)
            {
                actions.Add("upload");
                content = await request.Content!.ReadAsByteArrayAsync(token);
                return Json(new { id = "probe-id", name = "fixture.txt", mimeType = "text/plain" });
            }
            if (request.Method == HttpMethod.Patch)
            {
                actions.Add("trash");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.True(body.RootElement.GetProperty("trashed").GetBoolean());
                Assert.Equal("/drive/v3/files/probe-id", uri.AbsolutePath);
                return Json(new { id = "probe-id", trashed = true });
            }
            if (uri.Query == "?alt=media")
            {
                actions.Add("download");
                Assert.Equal("/drive/v3/files/probe-id", uri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            }
            return Json(new { files = Array.Empty<object>() });
        }));
        var session = new GoogleDriveSession(http, store);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var expected = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)!.FullName;
        builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(path, listener => listener.Use(next => connection =>
        {
            if (connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } peer &&
                DrivePeer.Classify(peer, expected, "/not-browser") is { } access)
            {
                connection.Features.Set(access);
                return next(connection);
            }
            connection.Abort();
            return Task.CompletedTask;
        })));
        try
        {
            await using var app = builder.Build();
            app.Use(DrivePeer.RestrictAsync);
            DriveEndpoints.Map(app, session, new GoogleDriveApi(http, session.GetAccessTokenAsync));
            await app.StartAsync(cancellation);
            using var first = new DesktopDriveClient(path);
            using var second = new DesktopDriveClient(path);
            Assert.False(await first.IsConnectedAsync(cancellation));
            Assert.False(await second.IsConnectedAsync(cancellation));
            await File.WriteAllTextAsync(clientFile, """
                { "installed": { "client_id": "12345678-fixture.apps.googleusercontent.com", "client_secret": "fixture-secret" } }
                """, cancellation);
            using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
            await first.ConnectAsync(clientFile, async url =>
            {
                Assert.Equal("accounts.google.com", url.Host);
                Assert.DoesNotContain("fixture-secret", url.AbsoluteUri, StringComparison.Ordinal);
                var query = HttpUtility.ParseQueryString(url.Query);
                using var response = await browser.GetAsync(new Uri(query["redirect_uri"]! + "?state=" + query["state"] + "&code=fixture-code"), cancellation);
                Assert.True(response.IsSuccessStatusCode);
            }, cancellation);
            Assert.True(await second.IsConnectedAsync(cancellation));
            Assert.Equal("fixture-refresh", store.Value?.RefreshToken);
            await second.ProbeAsync(cancellation);
            Assert.Equal(new[] { "start", "upload", "download", "trash" }, actions);
            Assert.Contains("No personal data", Encoding.UTF8.GetString(content), StringComparison.Ordinal);
            await first.DownloadAsync("probe-id", destination, cancellation);
            Assert.Equal(content, await File.ReadAllBytesAsync(destination, cancellation));
            if (OperatingSystem.IsLinux())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(destination));
            await Assert.ThrowsAsync<GoogleDriveException>(() => first.DownloadAsync("probe-id", destination, cancellation));
            var chosen = Path.Combine(root, "chosen.txt");
            await File.WriteAllTextAsync(chosen, "another synthetic file", cancellation);
            await first.UploadAsync("root", chosen, null, cancellation);
            Assert.Equal("another synthetic file", Encoding.UTF8.GetString(content));
            await first.CreateFolderAsync("root", "Legacy", cancellation);
            var project = await first.CreateFolderWithIdAsync("root", "Project", cancellation);
            Assert.Equal("project-id", project);
            Assert.Equal("nested-id", await first.CreateFolderWithIdAsync(project, "Nested", cancellation));
            await second.DisconnectAsync(cancellation);
            Assert.False(await first.IsConnectedAsync(cancellation));
            Assert.Null(store.Value);
            await app.StopAsync(cancellation);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task OneReauthorisationLetsFilesReadAndWriteButBrowserKeepsItsOriginalFolder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var root = Directory.CreateTempSubdirectory("atomic-drive-full-").FullName;
        var filesPath = Path.Combine(root, "files.sock");
        var browserPath = Path.Combine(root, "browser.sock");
        var oauth = new GoogleDriveClient("12345678-fixture.apps.googleusercontent.com", "fixture-secret");
        var store = new GoogleDriveTests.MemoryGrantStore { LegacyClient = oauth };
        byte[] contents = "existing file"u8.ToArray();
        var authorisations = 0;
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
            {
                authorisations++;
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("authorization_code", fields["grant_type"]);
                Assert.Equal(oauth.ClientId, fields["client_id"]);
                Assert.Equal(oauth.ClientSecret, fields["client_secret"]);
                return Json(new { access_token = "full-token", refresh_token = "full-refresh", token_type = "Bearer", expires_in = 3600,
                    scope = GoogleDriveSession.Scope });
            }
            Assert.Equal("full-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("www.googleapis.com", uri.Host);
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/upload/drive/v3/files/existing", uri.AbsolutePath);
                var response = Json(new { });
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files/existing?upload_id=test");
                return response;
            }
            if (request.Method == HttpMethod.Put)
            {
                contents = await request.Content!.ReadAsByteArrayAsync(token);
                return Json(Existing());
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (query["alt"] == "media")
            {
                Assert.Equal("/drive/v3/files/existing", uri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) };
            }
            GoogleDriveEntry[] entries = query["q"] switch
            {
                "'root' in parents and trashed = false" => [Existing()],
                "'root' in parents and trashed = false and name = 'ATOMIC Browser Bookmarks'" => [
                    new("bookmarks", BookmarkDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true),
                    new("ordinary", BookmarkDrive.FolderName, GoogleDriveEntry.FolderType)],
                "'bookmarks' in parents and trashed = false" => [],
                _ => throw new InvalidOperationException("Unexpected Drive query."),
            };
            return Json(new { files = entries });
        }));
        var session = new GoogleDriveSession(http, store);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(filesPath, listener => AddAccess(listener, false));
            options.ListenUnixSocket(browserPath, listener => AddAccess(listener, true));
        });
        try
        {
            await using var app = builder.Build();
            var google = new GoogleDriveApi(http, session.GetAccessTokenAsync);
            app.Use(DrivePeer.RestrictAsync);
            DriveEndpoints.Map(app, session, google);
            new BookmarkDrive(google).Map(app);
            await app.StartAsync(cancellation);
            using var files = new DesktopDriveClient(filesPath);
            using var browser = new DesktopDriveClient(browserPath);
            using var callback = new HttpClient(new HttpClientHandler { UseProxy = false });

            Assert.Equal(new DriveStatus(false, true), await files.GetStatusAsync(cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => files.ListAsync("root", cancellation));
            Assert.Equal(0, authorisations);
            await files.ConnectAsync(null, async url =>
            {
                var query = HttpUtility.ParseQueryString(url.Query);
                Assert.Equal(GoogleDriveSession.Scope, query["scope"]);
                Assert.Equal("false", query["include_granted_scopes"]);
                using var response = await callback.GetAsync(new Uri(query["redirect_uri"]! + "?state=" + query["state"] + "&code=fixture"), cancellation);
                Assert.True(response.IsSuccessStatusCode);
            }, cancellation);
            Assert.Equal(new GoogleDriveGrant(oauth, "full-refresh"), store.Value);
            var file = Assert.Single(await files.ListAsync("root", cancellation));
            Assert.False(file.IsAppAuthorised);
            var destination = Path.Combine(root, "download.txt");
            await files.DownloadAsync(file.Id, destination, cancellation);
            Assert.Equal("existing file", await File.ReadAllTextAsync(destination, cancellation));
            await File.WriteAllTextAsync(destination, "edited in Files", cancellation);
            await files.UploadAsync("root", destination, file.Id, cancellation);
            Assert.Equal("edited in Files", Encoding.UTF8.GetString(contents));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ListAsync("root", cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.DownloadAsync(file.Id, Path.Combine(root, "blocked.txt"), cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.UploadAsync("root", destination, file.Id, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.OpenBookmarksAsync("ordinary", cancellation));
            Assert.Equal("bookmarks", (await browser.OpenBookmarksAsync("bookmarks", cancellation)).Folder);
            Assert.Equal(1, authorisations);
            await files.DisconnectAsync(cancellation);
            Assert.Equal(new DriveStatus(false, false), await files.GetStatusAsync(cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.OpenBookmarksAsync("bookmarks", cancellation));
            await app.StopAsync(cancellation);
        }
        finally { Directory.Delete(root, recursive: true); }

        static GoogleDriveEntry Existing() => new("existing", "Before ATOMIC.txt", "text/plain");
        static void AddAccess(ListenOptions listener, bool browserOnly) => listener.Use(next => connection =>
        {
            connection.Features.Set(new DrivePeer.Access(browserOnly));
            return next(connection);
        });
    }

    [Theory]
    [InlineData("/usr/lib/atomic-suite/releases/atomic-desktop-fixture", "/usr/lib/atomic-suite/apps/atomic-files", "/usr/lib/atomic-suite/apps/atomic-browser")]
    [InlineData("/usr/local/lib/atomic-suite/releases/fixture", "/usr/local/lib/atomic-suite/releases/fixture", "/usr/local/lib/atomic-suite/releases/fixture")]
    public void WorkerUsesTheExactApphostsForThePackageLayout(string release, string filesRoot, string browserRoot)
    {
        var (files, browser) = DrivePeer.ApplicationPaths(Path.Combine(release, "session/drive/Atomic.Drive.Service"));
        Assert.Equal(Path.Combine(filesRoot, "Applications/Files/Atomic.Files"), files);
        Assert.Equal(Path.Combine(browserRoot, "Applications/Browser/sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop"), browser);
    }

    [Fact]
    public async Task PeerCheckRejectsAnUnexpectedExecutable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"atomic-peer-{Guid.NewGuid():N}.sock");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        var endpoint = new System.Net.Sockets.UnixDomainSocketEndPoint(path);
        listener.Bind(endpoint);
        listener.Listen(1);
        using var client = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        await client.ConnectAsync(endpoint, timeout.Token);
        using var peer = await listener.AcceptAsync(timeout.Token);
        var expected = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)!.FullName;
        Assert.Null(DrivePeer.Classify(peer, "/not-files", "/not-browser"));
        Assert.Equal(new DrivePeer.Access(false), DrivePeer.Classify(peer, expected, "/not-browser"));
        Assert.Equal(new DrivePeer.Access(true), DrivePeer.Classify(peer, "/not-files", expected));
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
