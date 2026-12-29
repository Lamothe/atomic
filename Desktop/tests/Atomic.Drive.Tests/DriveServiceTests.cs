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
            var browsing = new GoogleDriveSession(http, new GoogleDriveTests.MemoryGrantStore(), DriveGrantPurpose.FilesReadOnly);
            DriveEndpoints.Map(app, session, new GoogleDriveApi(http, session.GetAccessTokenAsync),
                browsing, new GoogleDriveApi(http, browsing.GetAccessTokenAsync));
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
            await second.DisconnectAsync(cancellation);
            Assert.False(await first.IsConnectedAsync(cancellation));
            Assert.Null(store.Value);
            await app.StopAsync(cancellation);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FilesCanBrowseWithSeparateReadOnlyConsentWithoutWideningBrowserAccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var root = Directory.CreateTempSubdirectory("atomic-drive-grants-").FullName;
        var filesPath = Path.Combine(root, "files.sock");
        var browserPath = Path.Combine(root, "browser.sock");
        var client = new GoogleDriveClient("12345678-fixture.apps.googleusercontent.com", "fixture-secret");
        var originalGrant = new GoogleDriveGrant(client, "per-file-refresh");
        var limitedStore = new GoogleDriveTests.MemoryGrantStore { Value = originalGrant };
        var browseStore = new GoogleDriveTests.MemoryGrantStore();
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal(client.ClientId, fields["client_id"]);
                Assert.Equal(client.ClientSecret, fields["client_secret"]);
                if (fields["grant_type"] == "authorization_code")
                {
                    Assert.Equal("browse-consent", fields["code"]);
                    return Json(new { access_token = "browse-token", refresh_token = "browse-refresh", token_type = "Bearer", expires_in = 3600,
                        scope = GoogleDriveSession.BrowseScope });
                }
                Assert.Equal("per-file-refresh", fields["refresh_token"]);
                return Json(new { access_token = "limited-token", token_type = "Bearer", expires_in = 3600, scope = GoogleDriveSession.Scope });
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("www.googleapis.com", uri.Host);
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (request.Headers.Authorization?.Parameter == "browse-token")
            {
                if (query["alt"] == "media")
                {
                    Assert.Equal("/drive/v3/files/pre-existing", uri.AbsolutePath);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("existing file") };
                }
                Assert.Equal("'root' in parents and trashed = false", query["q"]);
                return Json(new { files = new[] { new { id = "pre-existing", name = "Before ATOMIC.txt", mimeType = "text/plain" } } });
            }
            Assert.Equal("limited-token", request.Headers.Authorization?.Parameter);
            return query["q"] switch
            {
                "'root' in parents and trashed = false and name = 'ATOMIC Browser Bookmarks'" =>
                    Json(new { files = new[] { new { id = "bookmarks", name = BookmarkDrive.FolderName, mimeType = GoogleDriveEntry.FolderType } } }),
                "'bookmarks' in parents and trashed = false" or "'root' in parents and trashed = false" =>
                    Json(new { files = Array.Empty<object>() }),
                _ => throw new InvalidOperationException("Unexpected query on the limited grant."),
            };
        }));
        var limited = new GoogleDriveSession(http, limitedStore);
        var browsing = new GoogleDriveSession(http, browseStore, DriveGrantPurpose.FilesReadOnly);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(filesPath, listener => AddAccess(listener, bookmarksOnly: false));
            options.ListenUnixSocket(browserPath, listener => AddAccess(listener, bookmarksOnly: true));
        });
        try
        {
            await using var app = builder.Build();
            var limitedApi = new GoogleDriveApi(http, limited.GetAccessTokenAsync);
            app.Use(DrivePeer.RestrictAsync);
            DriveEndpoints.Map(app, limited, limitedApi, browsing, new GoogleDriveApi(http, browsing.GetAccessTokenAsync));
            new BookmarkDrive(limitedApi).Map(app);
            await app.StartAsync(cancellation);
            using var files = new DesktopDriveClient(filesPath);
            using var browser = new DesktopDriveClient(browserPath);
            using var callback = new HttpClient(new HttpClientHandler { UseProxy = false });

            Assert.True(await files.IsConnectedAsync(cancellation));
            Assert.False(await files.IsBrowseConnectedAsync(cancellation));
            Assert.Empty(await files.ListAsync("root", cancellation));
            await files.ConnectBrowseAsync(null, async url =>
            {
                var query = HttpUtility.ParseQueryString(url.Query);
                Assert.Equal(GoogleDriveSession.BrowseScope, query["scope"]);
                Assert.Equal("false", query["include_granted_scopes"]);
                // The separate queue keeps bookmark sync usable while the user decides on Drive consent.
                Assert.Equal("bookmarks", (await browser.OpenBookmarksAsync(null, cancellation)).Folder);
                using var response = await callback.GetAsync(new Uri(query["redirect_uri"]! + "?state=" + query["state"] + "&code=browse-consent"), cancellation);
                Assert.True(response.IsSuccessStatusCode);
            }, cancellation);
            Assert.Equal(originalGrant, limitedStore.Value);
            Assert.Equal(new GoogleDriveGrant(client, "browse-refresh"), browseStore.Value);
            Assert.True(await files.IsBrowseConnectedAsync(cancellation));
            var file = Assert.Single(await files.ListAsync("root", cancellation, readOnly: true));
            Assert.Equal("Before ATOMIC.txt", file.Name);
            var destination = Path.Combine(root, "download.txt");
            await files.DownloadAsync(file.Id, destination, cancellation, readOnly: true);
            Assert.Equal("existing file", await File.ReadAllTextAsync(destination, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.IsBrowseConnectedAsync(cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ListAsync("root", cancellation, readOnly: true));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.DownloadAsync(file.Id, Path.Combine(root, "blocked.txt"), cancellation, readOnly: true));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.DisconnectBrowseAsync(cancellation));
            Assert.Equal("bookmarks", (await browser.OpenBookmarksAsync("bookmarks", cancellation)).Folder);
            await files.DisconnectBrowseAsync(cancellation);
            Assert.False(await files.IsBrowseConnectedAsync(cancellation));
            Assert.Null(browseStore.Value);
            Assert.Equal(originalGrant, limitedStore.Value);
            await app.StopAsync(cancellation);
        }
        finally { Directory.Delete(root, recursive: true); }

        static void AddAccess(ListenOptions listener, bool bookmarksOnly) => listener.Use(next => connection =>
        {
            connection.Features.Set(new DrivePeer.Access(bookmarksOnly));
            return next(connection);
        });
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
