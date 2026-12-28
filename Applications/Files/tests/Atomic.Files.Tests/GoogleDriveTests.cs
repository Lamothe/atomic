using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Xunit;

namespace Atomic.Files.Tests;

public sealed class GoogleDriveTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("atomic-drive-test-").FullName;

    [Fact]
    public async Task ListsAllPagesAndUsesTheSelectedFolder()
    {
        var calls = 0;
        using var http = Handler(async (request, _) =>
        {
            await Task.CompletedTask;
            Assert.Equal(HttpMethod.Get, request.Method);
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.Equal("'fixture-folder' in parents and trashed = false", query["q"]);
            return ++calls == 1
                ? Json(new { nextPageToken = "next&?", files = new[] { Entry("image", "Photo.jpg", "image/jpeg") } })
                : PageTwo(query["pageToken"]);
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var files = await Api(http).ListAsync("fixture-folder", cancellation.Token);
        Assert.Equal(2, calls);
        Assert.Collection(files, folder => Assert.True(folder.IsFolder), file => Assert.Equal("Photo.jpg", file.Name));

        static HttpResponseMessage PageTwo(string? token)
        {
            Assert.Equal("next&?", token);
            return Json(new { files = new[] { Entry("folder", "Subfolder", GoogleDriveEntry.FolderType) } });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadsOrReplacesTheChosenFileWithoutChangingFolderOrNameOnReplace(bool replace)
    {
        var path = Path.Combine(root, "fixture.txt");
        const string bytes = "test document\n";
        await File.WriteAllTextAsync(path, bytes);
        var calls = 0;
        using var http = Handler(async (request, cancellation) =>
        {
            var uri = request.RequestUri!;
            if (++calls == 1)
            {
                Assert.Equal(replace ? HttpMethod.Patch : HttpMethod.Post, request.Method);
                Assert.Equal(replace ? "/upload/drive/v3/files/file-id" : "/upload/drive/v3/files", uri.AbsolutePath);
                Assert.Equal("resumable", HttpUtility.ParseQueryString(uri.Query)["uploadType"]);
                Assert.Equal(bytes.Length.ToString(), Assert.Single(request.Headers.GetValues("X-Upload-Content-Length")));
                using var metadata = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                if (replace)
                    Assert.Empty(metadata.RootElement.EnumerateObject());
                else
                {
                    Assert.Equal("fixture.txt", metadata.RootElement.GetProperty("name").GetString());
                    Assert.Equal("folder-id", metadata.RootElement.GetProperty("parents")[0].GetString());
                }
                return UploadSession("https://www.googleapis.com/upload/drive/v3/files?upload_id=fixture");
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("fixture", HttpUtility.ParseQueryString(uri.Query)["upload_id"]);
            Assert.Equal(bytes.Length, request.Content!.Headers.ContentLength);
            Assert.Equal(bytes, await request.Content.ReadAsStringAsync(cancellation));
            return Json(Entry("file-id", "fixture.txt", "text/plain"));
        });
        await Api(http).UploadAsync("folder-id", path, replace ? "file-id" : null, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("https://example.invalid/upload/drive/v3/files?upload_id=bad")]
    [InlineData("http://www.googleapis.com/upload/drive/v3/files?upload_id=bad")]
    [InlineData("https://www.googleapis.com/drive/v3/files?upload_id=bad")]
    [InlineData("https://www.googleapis.com:444/upload/drive/v3/files?upload_id=bad")]
    public async Task DoesNotSendTheTokenOrFileToAnUnexpectedUploadEndpoint(string endpoint)
    {
        var path = Path.Combine(root, "fixture.txt");
        await File.WriteAllTextAsync(path, "fixture");
        var calls = 0;
        using var http = Handler((_, _) =>
        {
            Assert.Equal(1, ++calls);
            return Task.FromResult(UploadSession(endpoint));
        });
        await Assert.ThrowsAsync<GoogleDriveException>(() => Api(http).UploadAsync("root", path, null, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task WritesPrivateLocalDownloadsAndNeverOverwritesAnExistingFile()
    {
        var path = Path.Combine(root, "download.txt");
        var calls = 0;
        using var http = Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/drive/v3/files/fixture-id?alt=media", request.RequestUri!.PathAndQuery);
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture", Encoding.UTF8) });
        });
        var api = Api(http);
        await api.DownloadAsync("fixture-id", path, CancellationToken.None);
        Assert.Equal("fixture", await File.ReadAllTextAsync(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        await Assert.ThrowsAsync<GoogleDriveException>(() => api.DownloadAsync("fixture-id", path, CancellationToken.None));
        Assert.Equal(1, calls);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(root)));
    }

    [Fact]
    public async Task CreatesFoldersOnlyInTheSelectedParent()
    {
        using var http = Handler(async (request, cancellation) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            Assert.Equal("ATOMIC", json.RootElement.GetProperty("name").GetString());
            Assert.Equal(GoogleDriveEntry.FolderType, json.RootElement.GetProperty("mimeType").GetString());
            Assert.Equal("folder-id", json.RootElement.GetProperty("parents")[0].GetString());
            return Json(Entry("new-folder", "ATOMIC", GoogleDriveEntry.FolderType));
        });
        await Api(http).CreateFolderAsync("folder-id", "ATOMIC", CancellationToken.None);
    }

    [Fact]
    public async Task OAuthCallbackRejectsInvalidStateAndRequestsOnlyPerFileAccess()
    {
        const string clientId = "12345678-fixture.apps.googleusercontent.com";
        const string secret = "not-a-real-client-secret";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var loopback = new HttpClient(new HttpClientHandler { UseProxy = false });
        string? challenge = null;
        string? redirect = null;
        Task? callback = null;
        using var tokenEndpoint = new HttpClient(new Stub(async (request, cancel) =>
        {
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.AbsoluteUri);
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancel));
            Assert.Equal("fixture-code", form["code"]);
            Assert.Equal(redirect, form["redirect_uri"]);
            Assert.Equal(clientId, form["client_id"]);
            Assert.Equal(secret, form["client_secret"]);
            var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Assert.Equal(expected, challenge);
            // The fake server attempts to return broader permissions. No keyring call may follow.
            return Json(new { access_token = "fixture", token_type = "Bearer", expires_in = 3600, scope = "https://www.googleapis.com/auth/drive" });
        }));
        var oauth = new GoogleDriveSession(tokenEndpoint, new MemoryGrantStore());
        var error = await Assert.ThrowsAsync<GoogleDriveException>(() => oauth.ConnectAsync(new GoogleDriveClient(clientId, secret), uri =>
        {
            Assert.Equal("accounts.google.com", uri.Host);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal(GoogleDriveSession.Scope, query["scope"]);
            Assert.Equal("S256", query["code_challenge_method"]);
            Assert.DoesNotContain(secret, uri.AbsoluteUri, StringComparison.Ordinal);
            challenge = query["code_challenge"];
            redirect = query["redirect_uri"];
            var target = new Uri(redirect!);
            Assert.Equal("127.0.0.1", target.Host);
            callback = SendCallbacksAsync(target, query["state"]!);
            return Task.CompletedTask;
        }, cancellation.Token));
        await callback!;
        Assert.Contains("per-file Drive access", error.Message, StringComparison.Ordinal);
        Assert.False(oauth.Connected);

        async Task SendCallbacksAsync(Uri target, string state)
        {
            using var invalid = await loopback.GetAsync(new Uri(target, "?state=wrong&code=unwanted"), cancellation.Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var duplicate = await loopback.GetAsync(new Uri(target, $"?state={state}&state=other&code=unwanted"), cancellation.Token);
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
            using var valid = await loopback.GetAsync(new Uri(target, $"?state={state}&code=fixture-code"), cancellation.Token);
            Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
            Assert.DoesNotContain("fixture-code", await valid.Content.ReadAsStringAsync(cancellation.Token), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RestoresTheSavedGrantRefreshesItAndClearsItOnDisconnect()
    {
        var client = new GoogleDriveClient("fixture.apps.googleusercontent.com", "fixture-secret");
        var store = new MemoryGrantStore { Value = new GoogleDriveGrant(client, "original-refresh") };
        var requests = 0;
        using var http = new HttpClient(new Stub(async (request, cancellation) =>
        {
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.AbsoluteUri);
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellation));
            Assert.Equal("refresh_token", form["grant_type"]);
            Assert.Equal("original-refresh", form["refresh_token"]);
            Assert.Equal("fixture.apps.googleusercontent.com", form["client_id"]);
            requests++;
            return Json(new { access_token = "new-access", refresh_token = "new-refresh", token_type = "Bearer", expires_in = 3600 });
        }));
        var session = new GoogleDriveSession(http, store);
        Assert.False(session.Connected);
        await session.RestoreAsync(CancellationToken.None);
        Assert.True(session.Connected);
        Assert.Equal("new-access", await session.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("new-access", await session.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(1, requests);
        Assert.Equal(new GoogleDriveGrant(client, "new-refresh"), store.Value);

        await session.DisconnectAsync(CancellationToken.None);
        Assert.False(session.Connected);
        Assert.Null(store.Value);
        Assert.Equal(1, requests);
    }

    private sealed class MemoryGrantStore : IGoogleDriveGrantStore
    {
        public GoogleDriveGrant? Value { get; set; }
        public Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation) => Task.FromResult(Value);
        public Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation)
        {
            Value = grant;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellation)
        {
            Value = null;
            return Task.CompletedTask;
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static object Entry(string id, string name, string mimeType) => new { id, name, mimeType };
    private static GoogleDriveApi Api(HttpClient http) => new(http, _ => Task.FromResult("fixture-token"));
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static HttpResponseMessage UploadSession(string uri)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Location = new Uri(uri);
        return response;
    }
    private static HttpClient Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) => new(new Stub((request, cancel) =>
    {
        Assert.Equal("www.googleapis.com", request.RequestUri!.Host);
        Assert.Equal("Bearer fixture-token", request.Headers.Authorization?.ToString());
        return handle(request, cancel);
    }));
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
