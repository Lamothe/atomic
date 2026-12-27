namespace Atomic.Desktop.Compositor.Tests;

/// <summary>AppLaunch failure reporting: missing binaries and immediate
/// nonzero exits must surface through the failed callback (the taskbar
/// turns it into a notification) instead of silently doing nothing.</summary>
public sealed class AppLaunchTests
{
    [Fact]
    public void MissingBinaryReportsFailure()
    {
        string? title = null;
        string? body = null;
        var pid = AppLaunch.Spawn(["/nonexistent/atomic-nope-xyz"], failed: (t, b) =>
        {
            title = t;
            body = b;
        });
        Assert.Null(pid);
        Assert.Equal("could not be launched", title);
        Assert.False(string.IsNullOrWhiteSpace(body));
    }

    [Fact]
    public async Task ImmediateNonzeroExitReportsFailure()
    {
        var failed = new TaskCompletionSource<(string, string)>();
        var pid = AppLaunch.Spawn(["/bin/false"], failed: (t, b) => failed.TrySetResult((t, b)));
        Assert.NotNull(pid);
        var (title, body) = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("closed unexpectedly", title);
        Assert.Contains("/bin/false", body);
    }

    [Fact]
    public async Task SuccessfulExitDoesNotReportFailure()
    {
        var exited = new TaskCompletionSource();
        var reported = false;
        var pid = AppLaunch.Spawn(["/bin/true"], exited: () => exited.TrySetResult(),
            failed: (_, _) => reported = true);
        Assert.NotNull(pid);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.False(reported);
    }
}
