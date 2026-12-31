using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class BookmarkDriveTests
{
    [Fact]
    public async Task MatchingBrowserPeerCanSyncReplicasButCannotUseGeneralDriveOperations()
    {
        const string folder = "test-bookmarks";
        const string replica = "bfe0782d-f891-47e8-869c-8a082b36b0c1.json";
        const string fileId = "one-replica";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        var root = Directory.CreateTempSubdirectory("atomic-bd-");
        var socket = Path.Combine(root.FullName, "drive.sock");
        var folderCreated = false;
        var duplicateFolder = false;
        var unrelatedFolder = false;
        var duplicateReplica = false;
        var uploads = 0;
        byte[]? bytes = null;
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, token) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("Bearer test-grant", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/v3/files")
            {
                Assert.False(folderCreated);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal(BookmarkDrive.FolderName, body.RootElement.GetProperty("name").GetString());
                Assert.Equal("root", body.RootElement.GetProperty("parents")[0].GetString());
                folderCreated = true;
                return Json(new GoogleDriveEntry(folder, BookmarkDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true));
            }
            if (request.Method == HttpMethod.Put)
            {
                bytes = await request.Content!.ReadAsByteArrayAsync(token);
                return Json(Entry());
            }
            if (uri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                uploads++;
                Assert.Equal(bytes is null ? HttpMethod.Post : HttpMethod.Patch, request.Method);
                Assert.Equal(bytes is null ? "/upload/drive/v3/files" : $"/upload/drive/v3/files/{fileId}", uri.AbsolutePath);
                if (bytes is null)
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    Assert.Equal(replica, body.RootElement.GetProperty("name").GetString());
                    Assert.Equal(folder, body.RootElement.GetProperty("parents")[0].GetString());
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=test");
                return response;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.Query == "?alt=media")
            {
                Assert.Equal($"/drive/v3/files/{fileId}", uri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes!) };
            }
            var query = HttpUtility.ParseQueryString(uri.Query)["q"];
            if (query == $"'root' in parents and trashed = false and name = '{BookmarkDrive.FolderName}'")
            {
                GoogleDriveEntry entry = new(folder, BookmarkDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true);
                return Json(new { files = unrelatedFolder ? [entry with { Id = "unrelated-folder", IsAppAuthorised = false }] :
                    !folderCreated ? [] : duplicateFolder ? [entry, entry with { Id = "another" }] : new[] { entry } });
            }
            var listing = $"'{folder}' in parents and trashed = false";
            Assert.True(query == listing || query == $"{listing} and name = '{replica}'", query);
            GoogleDriveEntry[] files = bytes is null ? [] : duplicateReplica ? [Entry(), Entry() with { Id = "another" }] : [Entry()];
            if (query == listing)
                files = [.. files, new GoogleDriveEntry("unrelated", "notes.txt", "text/plain")];
            return Json(new { files });
        }));
        var google = new GoogleDriveApi(http, _ => Task.FromResult("test-grant"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var expected = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: true)!.FullName;
        builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socket, listener => listener.Use(next => connection =>
        {
            if (connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } peer &&
                DrivePeer.Classify(peer, "/not-files", expected) is { } access)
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
            DriveEndpoints.Map(app, new GoogleDriveSession(http, new GoogleDriveTests.MemoryGrantStore()), google);
            new BookmarkDrive(google).Map(app);
            await app.StartAsync(cancellation);
            using var client = new DesktopDriveClient(socket);
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.IsConnectedAsync(cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.ConnectAsync(null, _ => Task.CompletedTask, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.ListAsync("root", cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.DisconnectAsync(cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.OpenBookmarksAsync("not-the-folder", cancellation));
            Assert.False(folderCreated);
            unrelatedFolder = true;
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.OpenBookmarksAsync(null, cancellation));
            Assert.False(folderCreated);
            unrelatedFolder = false;
            var opened = await client.OpenBookmarksAsync(null, cancellation);
            Assert.Equal(folder, opened.Folder);
            Assert.Empty(opened.Replicas);
            Assert.Null(await client.ReadBookmarkAsync(folder, replica, cancellation));
            await client.WriteBookmarkAsync(folder, replica, "first"u8.ToArray(), cancellation);
            await client.WriteBookmarkAsync(folder, replica, "second"u8.ToArray(), cancellation);
            Assert.Equal("second"u8.ToArray(), await client.ReadBookmarkAsync(folder, replica, cancellation));
            Assert.Equal(new DriveBookmarkReplica(fileId, replica, "8"), Assert.Single((await client.OpenBookmarksAsync(folder, cancellation)).Replicas));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.WriteBookmarkAsync(folder, "other.txt", [1], cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.WriteBookmarkAsync("wrong-folder", replica, [1], cancellation));
            duplicateReplica = true;
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.OpenBookmarksAsync(folder, cancellation));
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.WriteBookmarkAsync(folder, replica, [1], cancellation));
            duplicateFolder = true;
            await Assert.ThrowsAsync<GoogleDriveException>(() => client.OpenBookmarksAsync(folder, cancellation));
            Assert.Equal(2, uploads);
            await app.StopAsync(cancellation);
        }
        finally { root.Delete(recursive: true); }

        static GoogleDriveEntry Entry() => new(fileId, replica, "application/octet-stream", "8", IsAppAuthorised: true);
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
