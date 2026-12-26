using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Atomic.Desktop.Compositor.Vault;

/// <summary>Minimal client for the Desktop vault broker. Applications call
/// Register once at startup (the broker verifies this process), then
/// List/Get for the entries their capabilities allow.</summary>
internal static class VaultClient
{
    internal static async Task<JsonDocument> RequestAsync(string socketPath, string json, CancellationToken cancellationToken = default)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
        await client.SendAsync(Encoding.UTF8.GetBytes(json + "\n"), cancellationToken);
        var buffer = new byte[64 * 1024];
        var text = new StringBuilder();
        while (true)
        {
            var read = await client.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
            if (read == 0)
                break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            if (text.ToString().Contains('\n'))
                break;
        }
        return JsonDocument.Parse(text.ToString());
    }

    internal static Task<JsonDocument> RegisterAsync(string socketPath, string appId, CancellationToken cancellationToken = default) =>
        RequestAsync(socketPath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["op"] = "register",
            ["appId"] = appId,
        }), cancellationToken);

    internal static Task<JsonDocument> ListAsync(string socketPath, CancellationToken cancellationToken = default) =>
        RequestAsync(socketPath, "{\"op\":\"list\"}", cancellationToken);

    internal static Task<JsonDocument> GetAsync(string socketPath, string entryId, CancellationToken cancellationToken = default) =>
        RequestAsync(socketPath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["op"] = "get",
            ["entryId"] = entryId,
        }), cancellationToken);
}
