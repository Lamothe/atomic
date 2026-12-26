using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Atomic.Desktop.Compositor.Tests;

public class BraviaPowerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WakeFollowsStandbyEvenWhenItsReplyIsAnError(bool accepted)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var power = new BraviaPower((IPEndPoint)listener.LocalEndpoint);

        power.SetBlanked(true);
        using (var standby = await listener.AcceptTcpClientAsync(deadline.Token))
        using (var stream = standby.GetStream())
        {
            await AssertCommand(stream, "*SCPOWR0000000000000000\n"u8.ToArray(), deadline.Token);
            power.SetBlanked(false);

            // The TV can send a notification first and split a response across writes.
            await stream.WriteAsync("*SNPOWR0000000000000001\n*SAPOWR"u8.ToArray(), deadline.Token);
            var result = accepted ? "0000000000000000\n"u8.ToArray() : "FFFFFFFFFFFFFFFF\n"u8.ToArray();
            await stream.WriteAsync(result, deadline.Token);
        }

        using var wake = await listener.AcceptTcpClientAsync(deadline.Token);
        using var wakeStream = wake.GetStream();
        await AssertCommand(wakeStream, "*SCPOWR0000000000000001\n"u8.ToArray(), deadline.Token);
        await wakeStream.WriteAsync("*SAPOWR0000000000000000\n"u8.ToArray(), deadline.Token);
    }

    [Fact]
    public async Task LogoutWakesTheDisplayAfterBlanking()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = (IPEndPoint)listener.LocalEndpoint;
        var standbyReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tv = Task.Run(async () =>
        {
            foreach (var request in new[] { "*SCPOWR0000000000000000\n"u8.ToArray(), "*SCPOWR0000000000000001\n"u8.ToArray() })
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                await AssertCommand(stream, request, deadline.Token);
                await stream.WriteAsync("*SAPOWR0000000000000000\n"u8.ToArray(), deadline.Token);
                standbyReceived.TrySetResult();
            }
        });

        using (var power = new BraviaPower(address))
        {
            power.SetBlanked(true);
            await standbyReceived.Task.WaitAsync(deadline.Token);
        }
        await tv;
    }

    [Fact]
    public async Task WakeFromVividSetsGamePictureModeWithPreSharedKey()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var video = new FakeVideoHandler(request =>
            request.Body.Contains("setPictureQualitySettings")
                ? """{"result":[],"id":1}"""
                : """{"result":[[{"target":"pictureMode","currentValue":"vivid","isAvailable":true,"candidate":[]}]],"id":1}""");
        using var http = new HttpClient(video);
        using var power = new BraviaPower((IPEndPoint)listener.LocalEndpoint, "test-key", http);

        var standbyReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tv = Task.Run(async () =>
        {
            foreach (var request in new[] { "*SCPOWR0000000000000000\n"u8.ToArray(), "*SCPOWR0000000000000001\n"u8.ToArray() })
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                await AssertCommand(stream, request, deadline.Token);
                await stream.WriteAsync("*SAPOWR0000000000000000\n"u8.ToArray(), deadline.Token);
                standbyReceived.TrySetResult();
            }
        });

        power.SetBlanked(true);
        await standbyReceived.Task.WaitAsync(deadline.Token);
        power.SetBlanked(false);
        await tv;
        await video.SetObserved.Task.WaitAsync(deadline.Token);

        Assert.Equal(2, video.Requests.Count);
        Assert.All(video.Requests, request => Assert.Equal("test-key", request.PreSharedKey));
        Assert.Contains("getPictureQualitySettings", video.Requests[0].Body);
        Assert.Contains("setPictureQualitySettings", video.Requests[1].Body);
        Assert.Contains("\"target\":\"pictureMode\"", video.Requests[1].Body);
        Assert.Contains("\"value\":\"game\"", video.Requests[1].Body);
    }

    [Fact]
    public async Task WakeAlreadyOnGameDoesNotWritePictureMode()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var video = new FakeVideoHandler(_ =>
            """{"result":[[{"target":"pictureMode","currentValue":"game","isAvailable":true,"candidate":[]}]],"id":1}""");
        using var http = new HttpClient(video);
        using var power = new BraviaPower((IPEndPoint)listener.LocalEndpoint, "test-key", http);

        var standbyReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tv = Task.Run(async () =>
        {
            foreach (var request in new[] { "*SCPOWR0000000000000000\n"u8.ToArray(), "*SCPOWR0000000000000001\n"u8.ToArray() })
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                await AssertCommand(stream, request, deadline.Token);
                await stream.WriteAsync("*SAPOWR0000000000000000\n"u8.ToArray(), deadline.Token);
                standbyReceived.TrySetResult();
            }
        });

        power.SetBlanked(true);
        await standbyReceived.Task.WaitAsync(deadline.Token);
        power.SetBlanked(false);
        await tv;
        await video.GetObserved.Task.WaitAsync(deadline.Token);
        // Give the worker a chance to (wrongly) write before asserting it did not.
        await Task.Delay(200);

        Assert.Single(video.Requests);
        Assert.Contains("getPictureQualitySettings", video.Requests[0].Body);
    }

    private sealed record VideoRequest(string Body, string? PreSharedKey);

    private sealed class FakeVideoHandler(Func<VideoRequest, string> respond) : HttpMessageHandler
    {
        internal List<VideoRequest> Requests { get; } = [];
        internal TaskCompletionSource GetObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SetObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            request.Headers.TryGetValues("X-Auth-PSK", out var keys);
            var seen = new VideoRequest(body, keys?.SingleOrDefault());
            lock (Requests)
            {
                Requests.Add(seen);
            }
            if (body.Contains("setPictureQualitySettings"))
            {
                SetObserved.TrySetResult();
            }
            else
            {
                GetObserved.TrySetResult();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(seen), Encoding.UTF8, "application/json"),
            };
        }
    }

    private static async Task AssertCommand(NetworkStream stream, byte[] expected, CancellationToken token)
    {
        var data = new byte[expected.Length];
        await stream.ReadExactlyAsync(data, token);
        Assert.Equal(expected, data);
    }
}
