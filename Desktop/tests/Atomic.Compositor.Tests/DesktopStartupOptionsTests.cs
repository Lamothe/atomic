namespace Atomic.Desktop.Compositor.Tests;

public sealed class DesktopStartupOptionsTests
{
    [Fact]
    public void LockedServiceFlagsDoNotBecomeASocketName()
    {
        Assert.True(DesktopStartupOptions.TryParse(["--start-locked", "--lock-pin"], out var options));
        Assert.Equal(new DesktopStartupOptions(null, true, true), options);
    }

    [Fact]
    public void ExplicitSocketNameStillWorksWithLockFlags()
    {
        Assert.True(DesktopStartupOptions.TryParse(["--start-locked", "wayland-test"], out var options));
        Assert.Equal(new DesktopStartupOptions("wayland-test", true, false), options);
        Assert.True(DesktopStartupOptions.TryParse([], out var normal));
        Assert.Equal(default, normal);
    }

    [Theory]
    [InlineData("--start-lock")]
    [InlineData("/tmp/desktop-socket")]
    [InlineData("..")]
    public void BadOptionsFailClosed(string argument) => Assert.False(DesktopStartupOptions.TryParse([argument], out _));
}
