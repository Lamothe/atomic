using System.Runtime.InteropServices;

namespace Atomic.Desktop.Drm.Tests;

/// <summary>
/// Pins the native struct layouts to x86_64 kernel ABI values taken from
/// include/uapi/drm/drm.h and drm_mode.h. A failure here invalidates every
/// ioctl in Atomic.Desktop.Drm.
/// </summary>
public class DrmLayoutTests
{
    [Theory]
    [InlineData(typeof(DrmVersion), 64)]
    [InlineData(typeof(DrmGetCap), 16)]
    [InlineData(typeof(DrmModeCardRes), 64)]
    [InlineData(typeof(DrmModeGetConnector), 80)]
    [InlineData(typeof(DrmModeModeInfo), 68)]
    [InlineData(typeof(DrmModeCrtc), 104)]
    [InlineData(typeof(DrmModeCursor), 28)]
    [InlineData(typeof(DrmModeGetEncoder), 20)]
    [InlineData(typeof(DrmModeFbCmd), 28)]
    [InlineData(typeof(DrmModeCrtcPageFlip), 24)]
    [InlineData(typeof(DrmModeCreateDumb), 32)]
    [InlineData(typeof(DrmModeMapDumb), 16)]
    [InlineData(typeof(DrmModeDestroyDumb), 4)]
    [InlineData(typeof(DrmEvent), 8)]
    [InlineData(typeof(DrmEventVblank), 32)]
    [InlineData(typeof(DrmModeConnectorSetProperty), 16)]
    [InlineData(typeof(DrmModeObjGetProperties), 32)]
    [InlineData(typeof(DrmModeGetProperty), 64)]
    public void StructSizes_MatchKernelAbi(Type type, int expectedSize)
    {
        Assert.Equal(expectedSize, Marshal.SizeOf(type));
    }

    [Theory]
    [InlineData(typeof(DrmVersion), "NameLen", 16)]
    [InlineData(typeof(DrmVersion), "Name", 24)]
    [InlineData(typeof(DrmVersion), "Desc", 56)]
    [InlineData(typeof(DrmModeCardRes), "CrtcIdPtr", 8)]
    [InlineData(typeof(DrmModeCardRes), "CountCrtcs", 36)]
    [InlineData(typeof(DrmModeCardRes), "MinHeight", 56)]
    [InlineData(typeof(DrmModeGetConnector), "ModesPtr", 8)]
    [InlineData(typeof(DrmModeGetConnector), "EncoderId", 44)]
    [InlineData(typeof(DrmModeGetConnector), "Connection", 60)]
    [InlineData(typeof(DrmModeGetConnector), "Pad", 76)]
    [InlineData(typeof(DrmModeModeInfo), "VScan", 22)]
    [InlineData(typeof(DrmModeModeInfo), "VRefresh", 24)]
    [InlineData(typeof(DrmModeModeInfo), "Type", 32)]
    [InlineData(typeof(DrmModeModeInfo), "Name", 36)]
    [InlineData(typeof(DrmModeCrtc), "CrtcId", 12)]
    [InlineData(typeof(DrmModeCrtc), "ModeValid", 32)]
    [InlineData(typeof(DrmModeCrtc), "Mode", 36)]
    [InlineData(typeof(DrmModeCursor), "CrtcId", 4)]
    [InlineData(typeof(DrmModeCursor), "Handle", 24)]
    [InlineData(typeof(DrmModeGetEncoder), "PossibleCrtcs", 12)]
    [InlineData(typeof(DrmModeFbCmd), "Handle", 24)]
    [InlineData(typeof(DrmModeCrtcPageFlip), "Flags", 8)]
    [InlineData(typeof(DrmModeCrtcPageFlip), "UserData", 16)]
    [InlineData(typeof(DrmModeCreateDumb), "Handle", 16)]
    [InlineData(typeof(DrmModeCreateDumb), "Pitch", 20)]
    [InlineData(typeof(DrmModeCreateDumb), "Size", 24)]
    [InlineData(typeof(DrmModeMapDumb), "Offset", 8)]
    [InlineData(typeof(DrmEventVblank), "UserData", 8)]
    [InlineData(typeof(DrmEventVblank), "Sequence", 24)]
    [InlineData(typeof(DrmEventVblank), "CrtcId", 28)]
    [InlineData(typeof(DrmModeConnectorSetProperty), "Value", 0)]
    [InlineData(typeof(DrmModeConnectorSetProperty), "PropId", 8)]
    [InlineData(typeof(DrmModeConnectorSetProperty), "ConnectorId", 12)]
    [InlineData(typeof(DrmModeObjGetProperties), "PropsPtr", 0)]
    [InlineData(typeof(DrmModeObjGetProperties), "PropValuesPtr", 8)]
    [InlineData(typeof(DrmModeObjGetProperties), "CountProps", 16)]
    [InlineData(typeof(DrmModeObjGetProperties), "ObjType", 24)]
    [InlineData(typeof(DrmModeGetProperty), "EnumBlobPtr", 8)]
    [InlineData(typeof(DrmModeGetProperty), "PropId", 16)]
    [InlineData(typeof(DrmModeGetProperty), "Flags", 20)]
    [InlineData(typeof(DrmModeGetProperty), "Name", 24)]
    [InlineData(typeof(DrmModeGetProperty), "CountValues", 56)]
    [InlineData(typeof(DrmModeGetProperty), "CountEnumBlobs", 60)]
    public void FieldOffsets_MatchKernelAbi(Type type, string field, int expectedOffset)
    {
        Assert.Equal(expectedOffset, Marshal.OffsetOf(type, field).ToInt32());
    }
}
