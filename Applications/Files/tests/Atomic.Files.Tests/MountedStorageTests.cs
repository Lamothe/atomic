using Xunit;

namespace Atomic.Files.Tests;

public sealed class MountedStorageTests
{
    [Fact]
    public void FindsPhysicalFilesystemsWithoutPromotingNetworkOrVirtualMounts()
    {
        string[] mounts =
        [
            "46 1 0:38 /root / rw shared:1 - btrfs /dev/nvme0n1p3 rw,subvol=/root",
            "136 46 259:2 / /boot rw - ext4 /dev/nvme0n1p2 rw",
            "146 46 0:38 /home /home rw - btrfs /dev/nvme0n1p3 rw,subvol=/home",
            "148 136 259:1 / /boot/efi rw - vfat /dev/nvme0n1p1 rw",
            "149 146 0:38 /home/user/share /srv/share rw - btrfs /dev/nvme0n1p3 rw,subvol=/home",
            "150 46 8:17 / /mnt/data rw - ext4 /dev/sdb1 rw",
            "151 150 8:17 / /mnt/data-alias rw - ext4 /dev/sdb1 rw",
            "152 150 8:17 /file /mnt/bind-file rw - ext4 /dev/sdb1 rw",
            "153 46 8:33 / /run/media/user/Backup\\040Disk rw - exfat /dev/sdc1 rw",
            "154 46 11:0 / /run/media/user/CD ro - iso9660 /dev/sr0 ro",
            "155 46 0:90 / /home/user/Google\\040Drive rw - fuse.rclone gdrive: rw",
            "156 46 0:95 / /mnt/fuse-test rw - fuse.rclone /dev/sdb1 rw",
            "157 46 0:96 / /mnt/network rw - cifs //server/share rw",
            "158 46 0:97 / /tmp rw - tmpfs tmpfs rw",
            "159 46 7:0 / /mnt/loop ro - squashfs /dev/loop0 ro",
            "160 46 8:17 / /mounted-over rw - ext4 /dev/sdb1 rw",
            "161 160 0:99 / /mounted-over rw - tmpfs tmpfs rw",
        ];

        var snapshot = MountedStorage.Discover(mounts, (_, source) => source switch
        {
            "/dev/nvme0n1p1" or "/dev/nvme0n1p2" or "/dev/nvme0n1p3" => new(source, "/dev/nvme0n1", false),
            "/dev/sdb1" => new(source, "/dev/sdb", false),
            "/dev/sdc1" => new(source, "/dev/sdc", true, "Work Backup"),
            "/dev/sr0" => new(source, source, true),
            _ => null,
        }, _ => true);

        Assert.Equal(new MountedStorage.Filesystem[]
        {
            new("/mnt/data", false, false),
            new("/run/media/user/Backup Disk", true, false, "Work Backup"),
            new("/run/media/user/CD", true, false),
        }, snapshot.Filesystems);
        Assert.Contains("/home/user/Google Drive", snapshot.RcloneMounts);
        Assert.Contains("/mnt/fuse-test", snapshot.RcloneMounts);
        Assert.DoesNotContain("/mnt/network", snapshot.RcloneMounts);
        Assert.Contains("/dev/nvme0n1p3", snapshot.MountedDevices);
        Assert.Contains("/dev/nvme0n1", snapshot.SystemDisks);
        Assert.Equal(new[] { "data", "Work Backup", "CD" }, snapshot.Filesystems.Select(x => x.DisplayName));
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/home", true)]
    [InlineData("/boot", true)]
    [InlineData("/boot/efi", true)]
    [InlineData("/bootable", false)]
    [InlineData("/home/backup", false)]
    public void OnlyHidesRedundantSystemMountPaths(string path, bool hidden) =>
        Assert.Equal(hidden, MountedStorage.HideTopLevelPath(path));

    [Fact]
    public void UdevLabelsKeepSpacesAndNonAsciiCharacters() =>
        Assert.Equal("Café disk", MountedStorage.DecodeLabel(@"Caf\xc3\xa9\x20disk"));

    [Fact]
    public void ProtectsAllPartitionsOnTheSystemDiskWhenBootedFromRemovableMedia()
    {
        string[] mounts =
        [
            "45 1 8:1 / / rw - ext4 /dev/sda1 rw",
            "46 45 8:2 / /media/documents rw - ext4 /dev/sda2 rw",
            "47 45 8:17 / /media/backup rw - ext4 /dev/sdb1 rw",
        ];
        var snapshot = MountedStorage.Discover(mounts, (_, source) => new(source, source[..^1], true), _ => true);

        Assert.Equal(new MountedStorage.Filesystem[]
        {
            new("/media/documents", true, true),
            new("/media/backup", true, false),
        }, snapshot.Filesystems);
    }
}
