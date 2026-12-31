using Atomic.Desktop.Compositor.Vault;

namespace Atomic.Desktop.Compositor.Tests;

public sealed class AppIdentityTests
{
    private const string Root = "/usr/lib/atomic-suite/";
    private const string Electron = Root + "electron/electron";
    private const string Browser = Root + "apps/atomic-browser/Applications/Browser";
    private const string Terminal = Root + "apps/atomic-terminal/Applications/Terminal/Atomic.Terminal";
    private const string Legacy = Root + "releases/atomic-desktop-123/Applications/Terminal/Atomic.Terminal";

    private static string? Owner(string path) => path switch
    {
        Electron => "atomic-electron",
        Browser + "/package.json" => "atomic-browser",
        Terminal => "atomic-terminal",
        Legacy => "atomic-desktop",
        _ => null,
    };

    [Fact]
    public void TrustsCorrectNativePackageAndLegacyLayout()
    {
        Assert.True(AppIdentity.IsTrustedRpm(Terminal, "atomic-terminal", [Terminal], Owner));
        Assert.True(AppIdentity.IsTrustedRpm(Legacy, "atomic-terminal", [Legacy], Owner));
        Assert.False(AppIdentity.IsTrustedRpm(Terminal, "atomic-browser", [Terminal], Owner));
        Assert.False(AppIdentity.IsTrustedRpm(Terminal, "atomic-terminal", [Terminal], _ => "atomic-desktop"));
    }

    [Fact]
    public void SharedElectronRequiresTheInstalledAppAsItsEntryPoint()
    {
        Assert.True(AppIdentity.IsTrustedRpm(Electron, "atomic-browser", [Electron, Browser, "--class=atomic-browser"], Owner));
        Assert.True(AppIdentity.IsTrustedRpm(Electron, "atomic-browser", [Electron, "--ozone-platform=wayland", Browser], Owner));
        Assert.False(AppIdentity.IsTrustedRpm(Electron, "atomic-browser", [Electron, "/tmp/app", Browser], Owner));
        Assert.False(AppIdentity.IsTrustedRpm(Electron, "atomic-browser", [Electron, Browser], path => path == Electron ? "atomic-electron" : null));
    }
}
