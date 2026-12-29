using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Compositor.Tests;

public sealed class DisplayStartupTests
{
    [Fact]
    public void ConnectedOutputStartsWithoutWaiting()
    {
        var output = DisplayStartup.WaitForOutput<int>(refresh =>
        {
            Assert.False(refresh);
            return (1, false);
        }, () => Assert.Fail("Startup waited despite finding an output"), TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, output);
    }

    [Fact]
    public void DisconnectedOutputsAreReprobedUntilOneConnects()
    {
        var probes = new List<bool>();
        var notices = 0;
        var output = DisplayStartup.WaitForOutput<int>(refresh =>
        {
            probes.Add(refresh);
            return probes.Count < 3 ? (null, true) : (1, false);
        }, () => notices++, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, output);
        Assert.Equal(new[] { false, true, true }, probes);
        Assert.Equal(1, notices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnusableGraphicsStopsProbing(bool afterDisconnect)
    {
        var probes = 0;
        var output = DisplayStartup.WaitForOutput<int>(_ => (null, ++probes == 1 && afterDisconnect),
            () => { }, TimeSpan.Zero, CancellationToken.None);

        Assert.Null(output);
        Assert.Equal(afterDisconnect ? 2 : 1, probes);
    }

    [Fact]
    public void ShutdownInterruptsTheRetryDelay()
    {
        using var cancellation = new CancellationTokenSource();
        var output = DisplayStartup.WaitForOutput<int>(refresh =>
        {
            Assert.False(refresh);
            return (null, true);
        }, cancellation.Cancel, Timeout.InfiniteTimeSpan, cancellation.Token);

        Assert.Null(output);
    }
}
