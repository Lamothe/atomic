using System.Globalization;

namespace Atomic.Updater;

internal sealed record FleetCpu(ulong Total, ulong Idle)
{
    public double? UsageSince(FleetCpu previous)
    {
        if (Total <= previous.Total || Idle < previous.Idle || Idle - previous.Idle > Total - previous.Total) return null;
        return 1 - (Idle - previous.Idle) / (double)(Total - previous.Total);
    }
}

internal sealed record FleetGpu(string Name, int? Percent);
internal sealed record FleetMetrics(Guid BootId, FleetDisk[] Disks, FleetMemory? Memory, FleetCpu? Cpu, FleetGpu[] Gpus)
{
    internal const string Resources = """
        /usr/bin/df -Pk / /boot /home /var 2>/dev/null | /usr/bin/awk 'NR > 1 && !seen[$6]++ {printf "DISK\t%s\t%s\t%s\t%s\n", $6, $2, $4, $5}'
        /usr/bin/awk '/^MemTotal:/ {t=$2} /^MemAvailable:/ {a=$2} END {if (t != "" && a != "") printf "MEM\t%s\t%s\n", t, a}' /proc/meminfo
        """;

    internal const string Usage = """
        /usr/bin/awk '$1 == "cpu" {printf "CPU"; for (i=2; i<=9 && i<=NF; i++) printf "\t%s", $i; printf "\n"; exit}' /proc/stat
        nvidia_reported=false
        if [ -x /usr/bin/nvidia-smi ]; then
            output=$(/usr/bin/timeout 2s /usr/bin/nvidia-smi --query-gpu=name,utilization.gpu --format=csv,noheader,nounits 2>/dev/null)
            if [ "$?" -eq 0 ] && [ -n "$output" ]; then
                printf '%s\n' "$output" | /usr/bin/awk -F ',[[:space:]]*' 'NF == 2 {printf "GPU\t%s\t%s\n", $1, $2}'
                nvidia_reported=true
            fi
        fi
        for card in /sys/class/drm/card[0-9]*; do
            case "${card##*/}" in *-*) continue;; esac
            [ -r "$card/device/vendor" ] || continue
            read -r vendor < "$card/device/vendor"
            case "$vendor" in
                0x1002) name=AMD;;
                0x8086) name=Intel;;
                0x10de) [ "$nvidia_reported" = false ] || continue; name=NVIDIA;;
                *) name=GPU;;
            esac
            pct=
            if [ -r "$card/device/gpu_busy_percent" ]; then read -r pct < "$card/device/gpu_busy_percent"; fi
            printf 'GPU\t%s (%s)\t%s\n' "$name" "${card##*/}" "$pct"
        done
        """;

    internal static (FleetDisk[] Disks, FleetMemory? Memory) ParseResources(ILookup<string, string[]> fields)
    {
        var disks = fields["DISK"].Select(line => line is [_, var path, var total, var available, var percent] &&
            long.TryParse(total, CultureInfo.InvariantCulture, out var size) && size > 0 &&
            long.TryParse(available, CultureInfo.InvariantCulture, out var free) && free >= 0
            ? new FleetDisk(path, size, free, percent) : null).OfType<FleetDisk>().ToArray();
        var memory = fields["MEM"].FirstOrDefault() is [_, var totalMem, var availableMem] &&
            long.TryParse(totalMem, CultureInfo.InvariantCulture, out var totalKiB) && totalKiB > 0 &&
            long.TryParse(availableMem, CultureInfo.InvariantCulture, out var availableKiB) && availableKiB >= 0 && availableKiB <= totalKiB
            ? new FleetMemory(totalKiB, availableKiB) : null;
        return (disks, memory);
    }

    internal static FleetMetrics Parse(Guid bootId, ILookup<string, string[]> fields)
    {
        var (disks, memory) = ParseResources(fields);
        var gpus = fields["GPU"].Where(line => line.Length == 3).Select(line => new FleetGpu(line[1],
            int.TryParse(line[2], CultureInfo.InvariantCulture, out var percent) && percent is >= 0 and <= 100 ? percent : null)).ToArray();
        return new(bootId, disks, memory, ParseCpu(fields["CPU"].FirstOrDefault()), gpus);
    }

    private static FleetCpu? ParseCpu(string[]? fields)
    {
        // Guest time is already accounted for in user/nice. Treat I/O wait as idle.
        if (fields is not { Length: 9 }) return null;
        ulong total = 0, idle = 0;
        for (var i = 1; i < fields.Length; i++)
        {
            if (!ulong.TryParse(fields[i], CultureInfo.InvariantCulture, out var value) || value > ulong.MaxValue - total) return null;
            total += value;
            if (i is 4 or 5) idle += value;
        }
        return new(total, idle);
    }
}
