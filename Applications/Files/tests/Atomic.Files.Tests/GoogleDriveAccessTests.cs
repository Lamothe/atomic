using Atomic.Drive;
using Xunit;

namespace Atomic.Files.Tests;

public sealed class GoogleDriveAccessTests
{
    [Theory]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, true, true)]
    [InlineData(false, false, false, false, false)]
    public async Task LimitedGrantControlsPasswordSetupIndependentlyOfReadOnlyBrowsing(bool readOnly,
        bool limited, bool canBrowse, bool canWrite, bool canConfigurePasswords)
    {
        var access = await GoogleDriveAccess.ReadAsync(_ => Task.FromResult(readOnly),
            _ => Task.FromResult(limited), CancellationToken.None);
        Assert.Equal(canBrowse, access.Connected);
        Assert.Equal(canWrite, access.CanWriteFiles);
        Assert.Equal(canConfigurePasswords, access.CanConfigurePasswords);
    }

    [Fact]
    public async Task LimitedStatusFailureDoesNotBreakTheReadOnlyView()
    {
        var access = await GoogleDriveAccess.ReadAsync(_ => Task.FromResult(true),
            _ => Task.FromException<bool>(new GoogleDriveException("Limited connection unavailable.")), CancellationToken.None);
        Assert.True(access.Connected);
        Assert.Null(access.LimitedConnected);
        Assert.False(access.CanWriteFiles);
        Assert.False(access.CanConfigurePasswords);
    }
}
