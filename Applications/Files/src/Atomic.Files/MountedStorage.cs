using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Atomic.Files;

internal static partial class MountedStorage
{
    internal sealed record BlockDevice(string Id, string DiskId, bool Removable, string? Label = null);
    internal sealed record Filesystem(string Path, bool Removable, bool ProtectFromEject, string? Label = null)
    {
        public string DisplayName => Label ?? System.IO.Path.GetFileName(Path);
    }

    internal sealed record Snapshot(IReadOnlyList<Filesystem> Filesystems, IReadOnlySet<string> MountedDevices,
        IReadOnlySet<string> SystemDisks, IReadOnlySet<string> RcloneMounts);
    private sealed record Mount(string Path, string Root, string Device, string Type, string Source, string Options);

    public static Snapshot Read() => Discover(
        System.IO.File.ReadLines("/proc/self/mountinfo"), FindBlockDevice, Directory.Exists);

    public static BlockDevice? InspectDevice(string path) => FindBlockDevice(null, path);

    public static bool HideTopLevelPath(string path) => path is "/" or "/home" or "/boot" ||
        path.StartsWith("/boot/", StringComparison.Ordinal);

    internal static Snapshot Discover(IEnumerable<string> lines,
        Func<string, string, BlockDevice?> findDevice, Func<string, bool> isDirectory)
    {
        var mounts = lines.Select(Parse).OfType<Mount>().GroupBy(mount => mount.Path)
            .Select(overlays => overlays.Last()).ToArray();
        var mounted = mounts.Select(mount => (Mount: mount, Device: DeviceFor(mount))).Where(entry => entry.Device is not null)
            .Select(entry => (entry.Mount, Device: entry.Device!)).ToArray();
        var systemDisks = mounted.Where(entry => HideTopLevelPath(entry.Mount.Path) ||
                entry.Mount.Path is "/usr" or "/var")
            .Select(entry => entry.Device.DiskId).ToHashSet(StringComparer.Ordinal);
        var filesystems = new HashSet<(string Device, string Root)>();
        var results = new List<Filesystem>();
        foreach (var (mount, device) in mounted)
        {
            // A bind of a subtree is not a new filesystem. Btrfs subvolumes have real roots of their own.
            if (mount.Root != "/" && (mount.Type != "btrfs" ||
                !mount.Options.Split(',').Contains($"subvol={mount.Root}")))
                continue;
            if (!isDirectory(mount.Path) || !filesystems.Add((device.Id, mount.Root)) ||
                HideTopLevelPath(mount.Path))
                continue;
            results.Add(new Filesystem(mount.Path, device.Removable, systemDisks.Contains(device.DiskId), device.Label));
        }
        var rcloneMounts = mounts.Where(mount => mount.Type == "fuse.rclone").Select(mount => mount.Path)
            .ToHashSet(StringComparer.Ordinal);
        return new Snapshot(results, mounted.Select(entry => entry.Device.Id).ToHashSet(StringComparer.Ordinal),
            systemDisks, rcloneMounts);

        BlockDevice? DeviceFor(Mount mount)
        {
            if (mount.Type == "zfs")
                return new BlockDevice(mount.Source, mount.Source.Split('/')[0], false);
            // Some block-backed filesystems report an anonymous major. Only use a device name
            // for those known types; arbitrary FUSE filesystems can give themselves any source name.
            if (mount.Device.StartsWith("0:", StringComparison.Ordinal) &&
                mount.Type is not ("btrfs" or "bcachefs" or "fuseblk" or "fuse.ntfs-3g"))
                return null;
            return findDevice(mount.Device, mount.Source);
        }
    }

    private static Mount? Parse(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var separator = Array.IndexOf(fields, "-", Math.Min(fields.Length, 6));
        if (separator == -1 || fields.Length < separator + 4)
            return null;
        return new Mount(Unescape(fields[4]), Unescape(fields[3]), fields[2], fields[separator + 1],
            Unescape(fields[separator + 2]), Unescape(fields[separator + 3]));
    }

    private static string Unescape(string value) => MountEscape().Replace(value,
        match => ((char)Convert.ToInt32(match.Value[1..], 8)).ToString());

    [GeneratedRegex(@"\\[0-7]{3}")]
    private static partial Regex MountEscape();

    private static BlockDevice? FindBlockDevice(string? numbers, string source)
    {
        try
        {
            DirectoryInfo? device = null;
            if (numbers is not null && DeviceNumbers().IsMatch(numbers))
            {
                var link = new DirectoryInfo($"/sys/dev/block/{numbers}");
                if (link.LinkTarget is not null)
                    device = link.ResolveLinkTarget(true) as DirectoryInfo;
            }
            if (device is null && source.StartsWith("/dev/", StringComparison.Ordinal))
            {
                var name = System.IO.File.ResolveLinkTarget(source, true)?.Name ?? Path.GetFileName(source);
                device = new DirectoryInfo($"/sys/class/block/{name}").ResolveLinkTarget(true) as DirectoryInfo;
            }
            if (device is null || !device.Exists)
                return null;
            var disk = System.IO.File.Exists(Path.Combine(device.FullName, "partition"))
                ? device.Parent ?? device : device;
            if (disk.FullName.StartsWith("/sys/devices/virtual/block/", StringComparison.Ordinal) &&
                (disk.Name.StartsWith("loop") || disk.Name.StartsWith("ram") || disk.Name.StartsWith("zram")))
                return null;
            var usb = disk.FullName.Split('/').Any(segment => UsbBus().IsMatch(segment));
            var removableFlag = Path.Combine(disk.FullName, "removable");
            var removable = usb || (System.IO.File.Exists(removableFlag) &&
                System.IO.File.ReadAllText(removableFlag).Trim() == "1");
            return new BlockDevice(device.FullName, disk.FullName, removable, ReadLabel(device));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Devices can vanish between reading mountinfo and inspecting sysfs.
            return null;
        }
    }

    private static string? ReadLabel(DirectoryInfo device)
    {
        try
        {
            var numbers = System.IO.File.ReadAllText(Path.Combine(device.FullName, "dev")).Trim();
            if (!DeviceNumbers().IsMatch(numbers))
                return null;
            const string prefix = "E:ID_FS_LABEL_ENC=";
            var line = System.IO.File.ReadLines($"/run/udev/data/b{numbers}")
                .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
            return line is not null && line.Length > prefix.Length ? DecodeLabel(line[prefix.Length..]) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string DecodeLabel(string label) => UdevEscape().Replace(label,
        match => Encoding.UTF8.GetString(Convert.FromHexString(match.Value.Replace(@"\x", "", StringComparison.Ordinal))));

    [GeneratedRegex(@"(?:\\x[0-9a-fA-F]{2})+")]
    private static partial Regex UdevEscape();

    [GeneratedRegex(@"^[0-9]+:[0-9]+$")]
    private static partial Regex DeviceNumbers();

    [GeneratedRegex(@"^usb[0-9]+$")]
    private static partial Regex UsbBus();
}

// GirCore 0.7 doesn't expose the Unix mount monitor; it watches the kernel mount table
// even for filesystems GIO's desktop volume monitor does not advertise.
internal sealed class UnixMountMonitor : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MountsChanged(IntPtr sender, IntPtr data);

    private readonly MountsChanged callback;
    private readonly CULong connection;
    private IntPtr monitor = Get();

    public UnixMountMonitor()
    {
        callback = (_, _) => Changed?.Invoke();
        connection = Connect(monitor, "mounts-changed", callback, IntPtr.Zero, IntPtr.Zero, 0);
    }

    public event Action? Changed;

    public void Dispose()
    {
        if (monitor == IntPtr.Zero)
            return;
        GObject.Internal.Functions.SignalHandlerDisconnect(monitor, connection);
        GObject.Internal.Object.Unref(monitor);
        monitor = IntPtr.Zero;
        GC.KeepAlive(callback);
    }

    [DllImport("libgio-2.0.so.0", EntryPoint = "g_unix_mount_monitor_get")]
    private static extern IntPtr Get();

    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data")]
    private static extern CULong Connect(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal,
        MountsChanged handler, IntPtr data, IntPtr destroy, int flags);
}
