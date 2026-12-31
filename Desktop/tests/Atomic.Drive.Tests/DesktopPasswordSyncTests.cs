using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Web;
using Atomic.Vault;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class DesktopPasswordSyncTests
{
    [Fact]
    public async Task OnlyDesktopConfiguresPolicyAndGoogleReceivesOnlyTheEncryptedVault()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("atomic-password-policy-");
        var browserSocket = Path.Combine(directory.FullName, "browser.sock");
        var desktopSocket = Path.Combine(directory.FullName, "files.sock");
        const string phrase = "fixture-strong-vault-passphrase";
        var login = new LoginRecord("https://example.org", "fixture-account", "fixture-site-password", 10);
        var folder = "folder-first-account";
        var writes = 0;
        byte[]? encrypted = null;
        var settings = new MemorySettings();
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, cancellation) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("test-grant", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Put)
            {
                Assert.StartsWith("/upload/drive/v3/files", uri.AbsolutePath, StringComparison.Ordinal);
                encrypted = await request.Content!.ReadAsByteArrayAsync(cancellation);
                var envelope = Encoding.UTF8.GetString(encrypted);
                foreach (var secret in new[] { login.Origin, login.Username, login.Password!, phrase })
                    Assert.DoesNotContain(secret, envelope, StringComparison.Ordinal);
                writes++;
                return Json(File());
            }
            if (uri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                Assert.Equal(encrypted is null ? HttpMethod.Post : HttpMethod.Patch, request.Method);
                var metadata = await request.Content!.ReadAsStringAsync(cancellation);
                Assert.DoesNotContain(login.Password!, metadata, StringComparison.Ordinal);
                Assert.DoesNotContain(phrase, metadata, StringComparison.Ordinal);
                var upload = Json(new { });
                upload.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=vault");
                return upload;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.AbsolutePath == "/drive/v3/files/vault-file" && uri.Query == "?alt=media")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(encrypted!) };
            var query = HttpUtility.ParseQueryString(uri.Query)["q"];
            GoogleDriveEntry[] files = query switch
            {
                $"'root' in parents and trashed = false and name = '{BrowserDrive.FolderName}'" =>
                    [new(folder, BrowserDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true)],
                _ when query == $"'{folder}' in parents and trashed = false and name = '{CloudVault.FileName}'" =>
                    encrypted is null ? [] : [File()],
                _ => throw new InvalidOperationException("Unexpected vault query."),
            };
            return Json(new { files });
        }));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(browserSocket, listener => AddAccess(listener, browser: true));
            options.ListenUnixSocket(desktopSocket, listener => AddAccess(listener, browser: false));
        });
        try
        {
            await using var app = builder.Build();
            app.Use(DrivePeer.RestrictAsync);
            var google = new GoogleDriveApi(http, _ => Task.FromResult("test-grant"));
            var session = new GoogleDriveSession(http, new GoogleDriveTests.MemoryGrantStore());
            DriveEndpoints.Map(app, session, google);
            new DesktopPasswordSync(new BrowserDrive(google), settings).Map(app);
            await app.StartAsync(token);
            using var browser = new DesktopDriveClient(browserSocket);
            using var desktop = new DesktopDriveClient(desktopSocket);
            Assert.False((await browser.GetPasswordPolicyAsync(token, browser: true)).Enabled);
            Assert.Null((await browser.ExchangePasswordsAsync([login], token)).Logins);
            Assert.Null(settings.Value);
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.SetPasswordSyncAsync(phrase, token));
            await Assert.ThrowsAsync<GoogleDriveException>(() => desktop.ExchangePasswordsAsync([login], token));
            await desktop.SetPasswordSyncAsync(phrase, token);
            Assert.Equal(folder, settings.Value?.Folder);
            Assert.True((await browser.GetPasswordPolicyAsync(token, browser: true)).Enabled);
            Assert.Equal(login, Assert.Single((await browser.ExchangePasswordsAsync([login], token)).Logins!));
            Assert.Equal(1, writes);
            await Assert.ThrowsAsync<GoogleDriveException>(() => desktop.SetPasswordSyncAsync("wrong-fixture-passphrase", token));
            Assert.Equal(phrase, settings.Value?.Passphrase);
            Assert.Equal(login, Assert.Single((await browser.ExchangePasswordsAsync([], token)).Logins!));
            Assert.Equal(1, writes);
            var deletion = login with { Password = null, Updated = 20 };
            await browser.ExchangePasswordsAsync([deletion], token);
            Assert.Equal(deletion, Assert.Single((await browser.ExchangePasswordsAsync([login], token)).Logins!));
            Assert.Equal(2, writes);
            folder = "folder-second-account";
            await Assert.ThrowsAsync<GoogleDriveException>(() => browser.ExchangePasswordsAsync([login], token));
            Assert.Equal(2, writes);
            await desktop.DisablePasswordSyncAsync(token);
            Assert.False((await browser.GetPasswordPolicyAsync(token, browser: true)).Enabled);
            Assert.Null((await browser.ExchangePasswordsAsync([login], token)).Logins);
            Assert.NotNull(encrypted);
            await app.StopAsync(token);
        }
        finally { directory.Delete(recursive: true); }

        GoogleDriveEntry File() => new("vault-file", CloudVault.FileName, "application/octet-stream", writes.ToString(), IsAppAuthorised: true);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static void AddAccess(ListenOptions listener, bool browser) => listener.Use(next => connection =>
    {
        connection.Features.Set(new DrivePeer.Access(browser));
        return next(connection);
    });

    private sealed class MemorySettings : IPasswordSyncSettings
    {
        public PasswordSyncSettings? Value { get; private set; }
        public Task<PasswordSyncSettings?> LoadAsync(CancellationToken cancellation) => Task.FromResult(Value);
        public Task SaveAsync(PasswordSyncSettings settings, CancellationToken cancellation)
        {
            Value = settings;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellation)
        {
            Value = null;
            return Task.CompletedTask;
        }
    }
}
