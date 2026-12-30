using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace Atomic.Drive;

/// <summary>Calls the Desktop service over its private local socket. It never receives a Google token.</summary>
public sealed class DesktopDriveClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;

    public DesktopDriveClient(string? socketPath = null)
    {
        http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (_, cancellation) =>
            {
                var path = socketPath ?? DriveProtocol.SocketPath()
                    ?? throw new IOException("The ATOMIC Desktop session is not available.");
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellation);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        }) { BaseAddress = new Uri("http://atomic-drive"), Timeout = TimeSpan.FromHours(1) };
    }

    public async Task<bool> IsConnectedAsync(CancellationToken cancellation) =>
        (await ReadAsync<DriveStatus>(HttpMethod.Get, "/status", cancellation)).Connected;

    public async Task<bool> IsBrowseConnectedAsync(CancellationToken cancellation) =>
        (await ReadAsync<DriveStatus>(HttpMethod.Get, "/browse/status", cancellation)).Connected;

    public Task ConnectAsync(string clientFile, Func<Uri, Task> launchBrowser, CancellationToken cancellation) =>
        SignInAsync("/connect", clientFile, launchBrowser, cancellation);

    public Task ConnectBrowseAsync(string? clientFile, Func<Uri, Task> launchBrowser, CancellationToken cancellation) =>
        SignInAsync(clientFile is null ? "/browse/connect?reuseClient=true" : "/browse/connect", clientFile, launchBrowser, cancellation);

    private async Task SignInAsync(string endpoint, string? clientFile, Func<Uri, Task> launchBrowser, CancellationToken cancellation)
    {
        await using var input = clientFile is null ? null : File.OpenRead(clientFile);
        if (input?.Length > DriveProtocol.MaxClientBytes)
            throw new GoogleDriveException("Choose the Desktop OAuth client JSON downloaded from Google Cloud.");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = input is null ? null : new StreamContent(input) };
        using var response = await SendAsync(request, cancellation);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation));
        var opened = false;
        while (await stream.ReadLineAsync(cancellation) is { } line)
        {
            var step = JsonSerializer.Deserialize<DriveSignIn>(line, Json);
            if (step?.Error is { } error)
                throw new GoogleDriveException(error);
            if (step?.Url is { } url && !opened && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri is { Scheme: "https", Host: "accounts.google.com", IsDefaultPort: true, UserInfo.Length: 0 })
            {
                opened = true;
                await launchBrowser(uri).WaitAsync(cancellation);
            }
            else if (step?.Connected == true && opened)
                return;
            else
                break;
        }
        throw new GoogleDriveException("The Desktop Drive service did not complete Google sign-in.");
    }

    public Task DisconnectAsync(CancellationToken cancellation) => CommandAsync("/disconnect", cancellation);
    public Task DisconnectBrowseAsync(CancellationToken cancellation) => CommandAsync("/browse/disconnect", cancellation);
    public Task<DrivePasswordPolicy> GetPasswordPolicyAsync(CancellationToken cancellation, bool browser = false) =>
        ReadAsync<DrivePasswordPolicy>(HttpMethod.Get, browser ? "/browser-sync/password-policy" : "/password-sync", cancellation);

    public async Task SetPasswordSyncAsync(string passphrase, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/password-sync")
        {
            Content = JsonContent.Create(new DrivePasswordSetup(passphrase)),
        };
        using var response = await SendAsync(request, cancellation);
    }

    public async Task DisablePasswordSyncAsync(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/password-sync");
        using var response = await SendAsync(request, cancellation);
    }

    public async Task<DrivePasswordExchange> ExchangePasswordsAsync(Atomic.Vault.LoginRecord[] logins, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/browser-sync/logins")
        {
            Content = JsonContent.Create(logins),
        };
        using var response = await SendAsync(request, cancellation);
        return await response.Content.ReadFromJsonAsync<DrivePasswordExchange>(Json, cancellation)
            ?? throw new GoogleDriveException("The Desktop password service did not return a result.");
    }

    public Task ProbeAsync(CancellationToken cancellation) => CommandAsync("/probe", cancellation);

    public Task<GoogleDriveEntry[]> ListAsync(string folder, CancellationToken cancellation, bool readOnly = false) =>
        ReadAsync<GoogleDriveEntry[]>(HttpMethod.Get, $"{ReadPrefix(readOnly)}/files?parent={Escape(folder)}", cancellation);

    public Task<DriveBookmarkSet> OpenBookmarksAsync(string? folder, CancellationToken cancellation) =>
        ReadAsync<DriveBookmarkSet>(HttpMethod.Post, folder is null ? "/bookmarks/open" : $"/bookmarks/open?folder={Escape(folder)}", cancellation);

    public async Task<byte[]?> ReadBookmarkAsync(string folder, string name, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BookmarkPath(folder, name));
        using var response = await SendAsync(request, cancellation, allowNotFound: true);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        return await ReadBoundedAsync(response, DriveProtocol.MaxBookmarkBytes, cancellation);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken cancellation)
    {
        await using var input = await response.Content.ReadAsStreamAsync(cancellation);
        using var contents = new MemoryStream();
        var buffer = new byte[65536];
        int length;
        while ((length = await input.ReadAsync(buffer, cancellation)) != 0)
        {
            if (contents.Length + length > limit)
                throw new GoogleDriveException("The sync file is too large.");
            contents.Write(buffer, 0, length);
        }
        return contents.ToArray();
    }

    public async Task WriteBookmarkAsync(string folder, string name, byte[] contents, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, BookmarkPath(folder, name)) { Content = new ByteArrayContent(contents) };
        using var response = await SendAsync(request, cancellation);
    }

    private static string BookmarkPath(string folder, string name) => $"/bookmarks/{Escape(name)}?folder={Escape(folder)}";

    public async Task<DriveBrowserFile> ReadBrowserFileAsync(BrowserFileKind kind, string? folder, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BrowserPath(kind, folder));
        using var response = await SendAsync(request, cancellation, allowNotFound: true);
        var parent = BrowserHeader(response, DriveProtocol.BrowserFolderHeader);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return new DriveBrowserFile(parent, null, null);
        var revision = BrowserHeader(response, DriveProtocol.BrowserRevisionHeader);
        var limit = kind == BrowserFileKind.Rules ? DriveProtocol.MaxSiteRuleBytes : DriveProtocol.MaxVaultBytes;
        return new DriveBrowserFile(parent, revision, await ReadBoundedAsync(response, limit, cancellation));
    }

    public async Task<string> WriteBrowserFileAsync(BrowserFileKind kind, string folder, string? revision, byte[] contents,
        CancellationToken cancellation)
    {
        var path = BrowserPath(kind, folder) + (revision is null ? "" : $"&revision={Escape(revision)}");
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent(contents) };
        using var response = await SendAsync(request, cancellation);
        return BrowserHeader(response, DriveProtocol.BrowserRevisionHeader);
    }

    private static string BrowserPath(BrowserFileKind kind, string? folder) =>
        (kind switch
        {
            BrowserFileKind.Rules => "/browser-sync/rules",
            BrowserFileKind.Vault => "/browser-sync/vault",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        }) + (folder is null ? "" : $"?folder={Escape(folder)}");

    private static string BrowserHeader(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) && values.FirstOrDefault() is { Length: > 0 } value ? value :
        throw new GoogleDriveException("The Desktop Drive service does not support this Browser sync request. Update ATOMIC Desktop.");

    public async Task CreateFolderAsync(string parent, string name, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/folders") { Content = JsonContent.Create(new DriveFolder(parent, name)) };
        using var response = await SendAsync(request, cancellation);
    }

    public async Task UploadAsync(string parent, string localPath, string? replaceId, CancellationToken cancellation)
    {
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var replace = replaceId is null ? "" : $"&replace={Escape(replaceId)}";
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/upload?parent={Escape(parent)}&name={Escape(Path.GetFileName(localPath))}{replace}") { Content = new StreamContent(file) };
        request.Content.Headers.ContentLength = file.Length;
        using var response = await SendAsync(request, cancellation);
    }

    public async Task DownloadAsync(string id, string destination, CancellationToken cancellation, bool readOnly = false)
    {
        var fullPath = Path.GetFullPath(destination);
        if (File.Exists(fullPath))
            throw new GoogleDriveException("That local file already exists. Choose a new name or location.");
        var temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, $".atomic-drive-{Guid.NewGuid():N}");
        var created = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReadPrefix(readOnly)}/files/{Escape(id)}");
            using var response = await SendAsync(request, cancellation);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(temporary, options))
            {
                created = true;
                await response.Content.CopyToAsync(file, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: false);
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task CommandAsync(string path, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await SendAsync(request, cancellation);
    }

    private async Task<T> ReadAsync<T>(HttpMethod method, string path, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, path);
        using var response = await SendAsync(request, cancellation);
        return await response.Content.ReadFromJsonAsync<T>(cancellation)
            ?? throw new GoogleDriveException("The Desktop Drive service returned an empty response.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation, bool allowNotFound = false)
    {
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation); }
        catch (HttpRequestException)
        {
            throw new GoogleDriveException("The Desktop Drive service is unavailable to this app. Try again shortly, or close and reopen the app if it was open during an update.");
        }
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound))
            return response;
        using (response)
        {
            var detail = response.Content.Headers.ContentType?.MediaType == "application/json"
                ? await response.Content.ReadFromJsonAsync<DriveFailure>(cancellation) : null;
            throw new GoogleDriveException(detail?.Error ?? "The Desktop Drive service did not complete the request.");
        }
    }

    private static string ReadPrefix(bool readOnly) => readOnly ? "/browse" : "";
    private static string Escape(string value) => Uri.EscapeDataString(value);
    public void Dispose() => http.Dispose();
}
