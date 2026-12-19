using System.Runtime.InteropServices;

namespace Atomic.Desktop.Drm;

/// <summary>Listens for kernel hotplug events on the DRM device driving the desktop.</summary>
public static partial class DrmHotplug
{
    private const string Udev = "libudev.so.1";

    public static unsafe void Watch(string devicePath, Action<uint?> changed, CancellationToken token)
    {
        var context = udev_new();
        if (context == 0)
        {
            throw new IOException("could not create udev context");
        }

        try
        {
            var monitor = udev_monitor_new_from_netlink(context, "kernel");
            if (monitor == 0)
            {
                throw new IOException("could not open kernel udev monitor");
            }

            try
            {
                if (udev_monitor_filter_add_match_subsystem_devtype(monitor, "drm", null) < 0 ||
                    udev_monitor_enable_receiving(monitor) < 0)
                {
                    throw new IOException("could not subscribe to DRM hotplug events");
                }

                var fd = new PollFd { Fd = udev_monitor_get_fd(monitor), Events = Libc.PollIn };
                while (!token.IsCancellationRequested)
                {
                    var ready = Libc.poll(&fd, 1, 250);
                    if (ready == 0 || (ready < 0 && Marshal.GetLastPInvokeError() == 4)) // EINTR
                    {
                        continue;
                    }

                    if (ready < 0 || (fd.Revents & Libc.PollIn) == 0)
                    {
                        throw new IOException("DRM hotplug monitor stopped receiving events");
                    }

                    var device = udev_monitor_receive_device(monitor);
                    if (device == 0)
                    {
                        continue;
                    }

                    try
                    {
                        if (Property(device, "HOTPLUG") == "1" && Property(device, "DEVNAME") == devicePath)
                        {
                            var connector = Property(device, "CONNECTOR");
                            changed(uint.TryParse(connector, out var id) ? id : null);
                        }
                    }
                    finally
                    {
                        udev_device_unref(device);
                    }
                }
            }
            finally
            {
                udev_monitor_unref(monitor);
            }
        }
        finally
        {
            udev_unref(context);
        }
    }

    private static string? Property(nint device, string key) =>
        Marshal.PtrToStringUTF8(udev_device_get_property_value(device, key));

    [LibraryImport(Udev)]
    private static partial nint udev_new();

    [LibraryImport(Udev)]
    private static partial nint udev_unref(nint context);

    [LibraryImport(Udev, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint udev_monitor_new_from_netlink(nint context, string name);

    [LibraryImport(Udev, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int udev_monitor_filter_add_match_subsystem_devtype(nint monitor, string subsystem, string? devtype);

    [LibraryImport(Udev)]
    private static partial int udev_monitor_enable_receiving(nint monitor);

    [LibraryImport(Udev)]
    private static partial int udev_monitor_get_fd(nint monitor);

    [LibraryImport(Udev)]
    private static partial nint udev_monitor_receive_device(nint monitor);

    [LibraryImport(Udev)]
    private static partial nint udev_monitor_unref(nint monitor);

    [LibraryImport(Udev, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint udev_device_get_property_value(nint device, string key);

    [LibraryImport(Udev)]
    private static partial nint udev_device_unref(nint device);
}
