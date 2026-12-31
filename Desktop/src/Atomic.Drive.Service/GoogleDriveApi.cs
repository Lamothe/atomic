using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Atomic.Drive;

internal sealed class GoogleDriveApi(HttpClient http, Func<CancellationToken, Task<string>> accessToken)
{
    private const string Drive = "https://www.googleapis.com/drive/v3/files";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string EntryFields = "id,name,mimeType,version,size,modifiedTime,isAppAuthorized";

    public async Task<GoogleDriveEntry[]> ListAsync(string folder, CancellationToken cancellation, string? name = null)
    {
        var filter = $"'{EscapeQuery(folder)}' in parents and trashed = false";
        if (name is not null)
            filter += $" and name = '{EscapeQuery(name)}'";
        var query = Uri.EscapeDataString(filter);
        var url = $"{Drive}?q={query}&pageSize=1000&fields=nextPageToken,files({EntryFields})";
        var files = new List<GoogleDriveEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        do
        {
            var endpoint = pageToken is null ? url : $"{url}&pageToken={Uri.EscapeDataString(pageToken)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var response = await SendAsync(request, cancellation);
            var page = await response.Content.ReadFromJsonAsync<DrivePage>(cancellation)
                ?? throw new GoogleDriveException("Google Drive returned no file list.");
            if (page.Files is not null)
                files.AddRange(page.Files.Where(file => !string.IsNullOrEmpty(file.Id) && file.Name is not null && file.MimeType is not null));
            pageToken = page.NextPageToken;
            if (pageToken is not null && !seen.Add(pageToken))
                throw new GoogleDriveException("Google Drive returned a repeated page of files.");
        } while (!string.IsNullOrEmpty(pageToken));
        return files.OrderBy(file => !file.IsFolder).ThenBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static string EscapeQuery(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("'", "\\'", StringComparison.Ordinal);

    public async Task CreateFolderAsync(string parent, string name, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Drive}?fields={EntryFields}")
        {
            Content = JsonContent.Create(new { name, mimeType = GoogleDriveEntry.FolderType, parents = new[] { parent } }),
        };
        using var response = await SendAsync(request, cancellation);
    }

    public async Task<GoogleDriveEntry> UploadAsync(string parent, string name, Stream source, long length,
        string? replaceId, CancellationToken cancellation)
    {
        var endpoint = replaceId is null ? Upload : $"{Upload}/{Uri.EscapeDataString(replaceId)}";
        using var start = new HttpRequestMessage(replaceId is null ? HttpMethod.Post : HttpMethod.Patch,
            $"{endpoint}?uploadType=resumable&fields={EntryFields}")
        {
            Content = replaceId is null ? JsonContent.Create(new { name = name, parents = new[] { parent } })
                : JsonContent.Create(new { }),
        };
        start.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
        start.Headers.Add("X-Upload-Content-Length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var session = await SendAsync(start, cancellation);
        var location = session.Headers.Location;
        if (!IsDriveUpload(location))
            throw new GoogleDriveException("Google Drive returned an unexpected upload address.");

        using var upload = new HttpRequestMessage(HttpMethod.Put, location) { Content = new StreamContent(source) };
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upload.Content.Headers.ContentLength = length;
        using var result = await SendAsync(upload, cancellation);
        var entry = await result.Content.ReadFromJsonAsync<GoogleDriveEntry>(cancellation);
        return entry is { Id.Length: > 0 } ? entry : throw new GoogleDriveException("Google Drive did not return the uploaded file ID.");
    }

    public async Task DownloadAsync(string id, Stream destination, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Drive}/{Uri.EscapeDataString(id)}?alt=media");
        using var response = await SendAsync(request, cancellation);
        await response.Content.CopyToAsync(destination, cancellation);
    }

    public async Task<byte[]> DownloadBoundedAsync(string id, int limit, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Drive}/{Uri.EscapeDataString(id)}?alt=media");
        using var response = await SendAsync(request, cancellation);
        if (response.Content.Headers.ContentLength > limit)
            throw new GoogleDriveException("The sync file is too large.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        while (await input.ReadAsync(buffer, cancellation) is var length && length != 0)
        {
            if (output.Length + length > limit)
                throw new GoogleDriveException("The sync file is too large.");
            output.Write(buffer, 0, length);
        }
        return output.ToArray();
    }

    internal async Task TrashTestFileAsync(string id, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Drive}/{Uri.EscapeDataString(id)}")
        {
            Content = JsonContent.Create(new { trashed = true }),
        };
        using var response = await SendAsync(request, cancellation);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(cancellation));
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (response.IsSuccessStatusCode)
            return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new GoogleDriveException(status switch
        {
            HttpStatusCode.Unauthorized => "Google no longer accepts this sign-in. Disconnect and connect again.",
            HttpStatusCode.Forbidden => "Google refused access to this file or operation.",
            HttpStatusCode.NotFound => "Google Drive could not find that file or folder.",
            HttpStatusCode.TooManyRequests => "Google Drive is busy. Try again shortly.",
            _ => $"Google Drive did not complete the request (HTTP {(int)status}).",
        });
    }

    private static bool IsDriveUpload(Uri? uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true }
        && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host is "www.googleapis.com" or "upload.googleapis.com"
        && (uri.AbsolutePath == "/upload/drive/v3/files" || uri.AbsolutePath.StartsWith("/upload/drive/v3/files/", StringComparison.Ordinal));

    private sealed record DrivePage(
        [property: JsonPropertyName("nextPageToken")] string? NextPageToken,
        [property: JsonPropertyName("files")] GoogleDriveEntry[]? Files);
}
