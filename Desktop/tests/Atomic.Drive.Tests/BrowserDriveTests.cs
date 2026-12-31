using System.Net;
using System.Net.Http.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class BrowserDriveTests
{
    [Fact]
    public async Task OnlyBrowserCanSyncItsFixedFilesAndStaleWritesAreRejected()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var root = Directory.CreateTempSubdirectory("atomic-sync-");
        var browserSocket = Path.Combine(root.FullName, "browser.sock");
        var filesSocket = Path.Combine(root.FullName, "files.sock");
        const string folder = "browser-folder";
        const string ruleName = "atomic-site-rules.json";
        const string vaultName = "atomic-vault.encrypted";
        var created = false;
        var duplicate = false;
        var ordinaryFile = false;
        var writes = 0;
        byte[]? bytes = null;
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, token) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("limited-token", request.Headers.Authorization?.Parameter);
            if (uri.AbsolutePath.StartsWith("/upload/") && request.Method != HttpMethod.Put)
            {
                Assert.Equal(bytes is null ? HttpMethod.Post : HttpMethod.Patch, request.Method);
                var metadata = await request.Content!.ReadAsStringAsync(token);
                if (bytes is null)
                {
                    Assert.Contains(ruleName, metadata);
                    Assert.Contains(folder, metadata);
                }
                var start = Json(new { });
                start.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=fixture");
                return start;
            }
            if (request.Method == HttpMethod.Put)
            {
                bytes = await request.Content!.ReadAsByteArrayAsync(token);
                writes++;
                return Json(Entry());
            }
            if (request.Method == HttpMethod.Post)
            {
                Assert.False(created);
                Assert.Contains(BrowserDrive.FolderName, await request.Content!.ReadAsStringAsync(token));
                created = true;
                return Json(new { id = folder });
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.Query == "?alt=media")
            {
                Assert.Equal("/drive/v3/files/test-file", uri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes!) };
            }
            GoogleDriveEntry[] files = HttpUtility.ParseQueryString(uri.Query)["q"] switch
            {
                $"'root' in parents and trashed = false and name = '{BrowserDrive.FolderName}'" => created
                    ? [new(folder, BrowserDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true)] : [],
                $"'{folder}' in parents and trashed = false and name = '{ruleName}'" => bytes is null ? [] : ordinaryFile ? [Entry() with { IsAppAuthorised = false }] : duplicate
                    ? [Entry(), Entry() with { Id = "other-file" }] : [Entry()],
                $"'{folder}' in parents and trashed = false and name = '{vaultName}'" => [],
                _ => throw new InvalidOperationException("Unexpected file query."),
            };
            return Json(new { files });
        }));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(browserSocket, listener => WithAccess(listener, true));
            options.ListenUnixSocket(filesSocket, listener => WithAccess(listener, false));
        });
        try
        {
            await using var app = builder.Build();
            app.Use(DrivePeer.RestrictAsync);
            var google = new GoogleDriveApi(http, _ => Task.FromResult("limited-token"));
            var session = new GoogleDriveSession(http, new GoogleDriveTests.MemoryGrantStore());
            DriveEndpoints.Map(app, session, google);
            new BrowserDrive(google).Map(app);
            await app.StartAsync(cancellation);
            using var browser = new DesktopDriveClient(browserSocket);
            using var fileManager = new DesktopDriveClient(filesSocket);
            await Assert.ThrowsAsync<GoogleDriveException>(() => fileManager.ReadBrowserFileAsync(BrowserFileKind.Vault, null, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ListAsync("root", cancellation));
            Assert.False(created);
            Assert.Equal(new DriveBrowserFile(folder, null, null), await browser.ReadBrowserFileAsync(BrowserFileKind.Rules, null, cancellation));
            var revision = await browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, null, "one"u8.ToArray(), cancellation);
            Assert.Equal("test-file:1", revision);
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, null, [2], cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.WriteBrowserFileAsync(BrowserFileKind.Rules, "wrong-folder", revision, [2], cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, revision,
                new byte[DriveProtocol.MaxSiteRuleBytes + 1], cancellation));
            var snapshot = await browser.ReadBrowserFileAsync(BrowserFileKind.Rules, folder, cancellation);
            Assert.Equal("one"u8.ToArray(), snapshot.Contents);
            Assert.Equal(revision, snapshot.Revision);
            await browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, snapshot.Revision, "two"u8.ToArray(), cancellation);
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, revision, [2], cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ReadBrowserFileAsync(BrowserFileKind.Vault, folder, cancellation));
            ordinaryFile = true;
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ReadBrowserFileAsync(BrowserFileKind.Rules, folder, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.WriteBrowserFileAsync(BrowserFileKind.Rules, folder, revision, [2], cancellation));
            ordinaryFile = false;
            duplicate = true;
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ReadBrowserFileAsync(BrowserFileKind.Rules, folder, cancellation));
            Assert.Equal(2, writes);
            await app.StopAsync(cancellation);
        }
        finally { root.Delete(recursive: true); }

        GoogleDriveEntry Entry() => new("test-file", ruleName, "application/octet-stream", writes.ToString(), IsAppAuthorised: true);
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        static void WithAccess(ListenOptions listener, bool browser) => listener.Use(next => connection =>
        {
            connection.Features.Set(new DrivePeer.Access(browser));
            return next(connection);
        });
    }
}
