using System.Globalization;

namespace IdNet.Server.Metrics;

/// <summary>One whole-host sample (plan sqlite-storage-and-server-dashboard task 08): CPU busy %, RAM used/total,
/// data-dir disk free/total, the 1/5/15-minute load average and swap used/total (plan #8). Every field is individually
/// optional — a source that cannot be read or parsed on this machine simply yields null while the rest of the sample
/// stays intact, so one broken metric never voids the tick.<para/>
/// <see cref="CpuPct"/> is the busy percentage over the interval since the previous <c>Sample()</c> call (the kernel
/// counters are cumulative), so the FIRST sample of a process has it null by construction.
/// <see cref="LoadAvg"/> is exactly three entries when present.
/// <see cref="SwapTotalBytes"/> is 0 (not null) on a host with no swap configured; <see cref="SwapUsedBytes"/> is
/// <c>SwapTotal − SwapFree</c> and null whenever either key is missing/malformed or free exceeds total.</summary>
public readonly record struct HostSample(
    double? CpuPct,
    long? RamUsedBytes,
    long? RamTotalBytes,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    string? DiskPath,
    IReadOnlyList<double>? LoadAvg,
    long? SwapUsedBytes,
    long? SwapTotalBytes);

/// <summary>Reads the host's own vitals for the Dashboard (task 08). Linux sources: <c>/proc/stat</c> aggregate
/// <c>cpu</c> line (busy % = delta between consecutive <see cref="Sample"/> calls, idle accounting included),
/// <c>/proc/meminfo</c> (RAM <c>MemTotal − MemAvailable</c>, swap <c>SwapTotal − SwapFree</c>, the file read once per
/// sample) and <c>/proc/loadavg</c>; disk usage via <see cref="DriveInfo"/>
/// resolved to the mount covering the server data directory.<para/>
/// Posture: ANY read or parse failure yields null for just that field — this class never throws. On non-Linux hosts
/// (no /proc) every source is skipped up front and each call returns an all-null sample object; disk numbers are part
/// of that same gate so a "sample" from an unsupported OS is unambiguously empty rather than half-truthful.<para/>
/// Testability: the three proc-file readers are injected as text providers (string fixtures in tests), the OS check is
/// overridable, and time lives with the caller loops, not here.</summary>
public sealed class HostMetricsSampler
{
    private readonly string _dataDir;
    private readonly Func<string?> _readProcStat;
    private readonly Func<string?> _readMemInfo;
    private readonly Func<string?> _readLoadAvg;
    private readonly bool _procFsOs;

    /// Cumulative (total jiffies, idle jiffies incl. iowait) of the aggregate cpu line at the previous Sample() call;
    /// null until the first successful read — the CPU % is defined only as a delta between two reads.
    private (long Total, long Idle)? _cpuBaseline;

    /// <param name="dataDir">Server data directory whose mount supplies the disk fields.</param>
    /// <param name="procStatReader">Text of /proc/stat (null = unreadable). Seam for fixture-driven tests.</param>
    /// <param name="memInfoReader">Text of /proc/meminfo. Seam for tests.</param>
    /// <param name="loadAvgReader">Text of /proc/loadavg. Seam for tests.</param>
    /// <param name="osIsLinux">Override for the OS gate (tests force the non-Linux path); default: real check.</param>
    public HostMetricsSampler(
        string dataDir,
        Func<string?>? procStatReader = null,
        Func<string?>? memInfoReader = null,
        Func<string?>? loadAvgReader = null,
        bool? osIsLinux = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        _dataDir = dataDir;
        _readProcStat = procStatReader ?? (() => ReadText("/proc/stat"));
        _readMemInfo = memInfoReader ?? (() => ReadText("/proc/meminfo"));
        _readLoadAvg = loadAvgReader ?? (() => ReadText("/proc/loadavg"));
        _procFsOs = osIsLinux ?? OperatingSystem.IsLinux();
    }

    /// <summary>Take one sample. Cheap and exception-free; safe to call from a timer loop. The first successful call
    /// only seeds the CPU baseline (CpuPct null); each later call reports busy % since the previous one.</summary>
    public HostSample Sample()
    {
        if (!_procFsOs)
        {
            return new HostSample(null, null, null, null, null, null, null, null, null); // unsupported OS: empty object, no probing
        }

        var cpuPct = SampleCpuPercent();
        var memInfo = SafeInvoke(_readMemInfo); // one read feeds both RAM and swap, so they describe the same instant
        var (ramUsed, ramTotal) = SampleMemory(memInfo);
        var (swapUsed, swapTotal) = SampleSwap(memInfo);
        var (diskFree, diskTotal, diskPath) = SampleDisk();
        var loadAvg = SampleLoadAvg();
        return new HostSample(cpuPct, ramUsed, ramTotal, diskFree, diskTotal, diskPath, loadAvg, swapUsed, swapTotal);
    }

    // ---- /proc/stat -----------------------------------------------------------------------------------------------

    private double? SampleCpuPercent()
    {
        var text = SafeInvoke(_readProcStat);
        var current = ParseCpuCounters(text);
        if (current is not { } cur)
        {
            return null; // unreadable/malformed this tick: keep the old baseline, omit CpuPct
        }

        var previous = _cpuBaseline;
        _cpuBaseline = cur; // every successful read re-bases, so a later malformed tick cannot pair with an ancient one
        if (previous is not { } prev)
        {
            return null; // first sample of this process: nothing to diff against
        }

        // Counters went backwards → the host rebooted mid-run (or wrapped): treat like a fresh baseline.
        var dTotal = cur.Total - prev.Total;
        var dIdle = cur.Idle - prev.Idle;
        if (dTotal <= 0 || dIdle < 0 || dIdle > dTotal)
        {
            return null;
        }

        var busy = 100.0 * (dTotal - dIdle) / dTotal;
        return Math.Clamp(busy, 0.0, 100.0);
    }

    /// <summary>Parse the aggregate <c>cpu </c> line of /proc/stat into cumulative totals. Layout: user nice system
    /// idle iowait irq softirq steal guest guest_nice — kernels differ in how many columns they print, so ≥4 numeric
    /// fields suffice and everything past idle/iowait rides along in Total. idle = idle + iowait (iowait is time NOT
    /// doing work). Per-core cpuN lines are skipped: only the leading "cpu" token matches.</summary>
    private static (long Total, long Idle)? ParseCpuCounters(string? statText)
    {
        if (statText is null)
        {
            return null;
        }

        try
        {
            foreach (var line in statText.Split('\n'))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (fields.Length == 0 || fields[0] != "cpu")
                {
                    continue; // per-core lines ("cpu0"), blank lines, intr/ctxt/etc.
                }

                if (fields.Length < 5)
                {
                    return null; // fewer than user nice system idle after the label: not a usable cpu line
                }

                var total = 0L;
                var idle = 0L;
                var anyBad = false;
                for (var i = 1; i < fields.Length; i++)
                {
                    if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                    {
                        anyBad = true;
                        break;
                    }

                    total += v;
                    if (i is 4 or 5)
                    {
                        idle += v; // split keeps the "cpu" label at [0], so [4]=idle, [5]=iowait when present
                    }
                }

                if (anyBad)
                {
                    return null;
                }

                return (total, Math.Min(idle, total)); // defensive: idle can never legitimately exceed total
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return null;
        }

        return null; // no aggregate cpu line at all
    }

    // ---- /proc/meminfo --------------------------------------------------------------------------------------------

    private static (long? Used, long? Total) SampleMemory(string? text)
    {
        if (text is null)
        {
            return (null, null);
        }

        var totalKb = ParseMemInfoKb(text, "MemTotal:");
        var availKb = ParseMemInfoKb(text, "MemAvailable:");
        long? ramTotal = totalKb is { } t ? SaturateMultiply(t, 1024) : null;
        long? ramUsed = totalKb is { } t2 && availKb is { } a && a <= t2 ? SaturateMultiply(t2 - a, 1024) : null;
        return (ramUsed, ramTotal);
    }

    /// <summary>Swap used/total in bytes from the same meminfo text as RAM. A host without swap prints
    /// <c>SwapTotal: 0 kB</c> / <c>SwapFree: 0 kB</c> → 0/0, not null. Used needs both keys and free ≤ total;
    /// a swap parse failure never touches the RAM fields.</summary>
    private static (long? Used, long? Total) SampleSwap(string? text)
    {
        if (text is null)
        {
            return (null, null);
        }

        var totalKb = ParseMemInfoKb(text, "SwapTotal:");
        var freeKb = ParseMemInfoKb(text, "SwapFree:");
        long? swapTotal = totalKb is { } t ? SaturateMultiply(t, 1024) : null;
        long? swapUsed = totalKb is { } t2 && freeKb is { } f && f <= t2 ? SaturateMultiply(t2 - f, 1024) : null;
        return (swapUsed, swapTotal);
    }

    /// <summary>Value in kB of one meminfo key ("MemTotal:"), or null when absent/malformed. The kernel prints whole
    /// numbers with the "kB" unit suffix; any other unit spelling is treated as unparseable rather than guessed.</summary>
    private static long? ParseMemInfoKb(string text, string key)
    {
        try
        {
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith(key, StringComparison.Ordinal))
                {
                    continue;
                }

                var rest = trimmed[key.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (rest.Length == 0 || !long.TryParse(rest[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kb))
                {
                    return null;
                }

                if (rest.Length > 1 && !string.Equals(rest[1], "kB", StringComparison.OrdinalIgnoreCase))
                {
                    return null; // unexpected unit: omit rather than misreport bytes by orders of magnitude
                }

                return kb >= 0 ? kb : null;
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return null;
        }

        return null;
    }

    // ---- /proc/loadavg ----------------------------------------------------------------------------------------------

    private IReadOnlyList<double>? SampleLoadAvg()
    {
        var text = SafeInvoke(_readLoadAvg);
        if (text is null)
        {
            return null;
        }

        try
        {
            var fields = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length < 3)
            {
                return null;
            }

            var values = new double[3];
            for (var i = 0; i < 3; i++)
            {
                if (!double.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || double.IsNaN(v) || v < 0)
                {
                    return null;
                }

                values[i] = v;
            }

            return values;
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return null;
        }
    }

    // ---- disk -------------------------------------------------------------------------------------------------------

    /// <summary>Free/total bytes and mount point of the filesystem backing <see cref="_dataDir"/>. DriveInfo throws on
    /// some pseudo/removable mounts — every access is guarded and a failure just omits the three fields.</summary>
    private (long? Free, long? Total, string? Path) SampleDisk()
    {
        try
        {
            var drive = FindMountForPath(_dataDir);
            if (drive is null)
            {
                return (null, null, null);
            }

            var full = drive.TotalSize; // .NET 10 spelling of total bytes (cross-platform since .NET Core)
            var free = drive.AvailableFreeSpace; // available-to-caller figure, deliberately not AvailableToUsable for root
            if (full <= 0 || free < 0 || free > full)
            {
                return (null, null, drive.Name);
            }

            return (free, full, drive.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (null, null, null); // unready/removable/vanished mount: omit the disk fields this tick
        }
    }

    /// <summary>The drive whose mount point is the longest prefix of <paramref name="path"/> — .NET has no
    /// GetMountsForPath, so match DriveInfo roots against the fully-qualified path ("/" always matches as fallback).</summary>
    private static DriveInfo? FindMountForPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        DriveInfo? best = null;
        var bestLength = -1;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var root = drive.RootDirectory.FullName;
                if (root.Length == 1 && (root[0] == '/' || Path.DirectorySeparatorChar != '\\' && root.EndsWith(':')))
                {
                    // "/" on Unix and "C:\" style roots match any absolute path under them.
                    if (bestLength < 1)
                    {
                        best = drive;
                        bestLength = 1;
                    }

                    continue;
                }

                root = Path.TrimEndingDirectorySeparator(root);
                if ((full.Equals(root, StringComparison.Ordinal) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    && root.Length > bestLength)
                {
                    best = drive;
                    bestLength = root.Length;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A drive we cannot stat simply never matches — keep scanning the others.
            }
        }

        return best;
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SafeInvoke(Func<string?> reader)
    {
        try
        {
            return reader();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null; // an injected provider that throws degrades to "unreadable", never through the sampler
        }
    }

    private static long SaturateMultiply(long value, long factor)
        => value <= long.MaxValue / factor ? value * factor : long.MaxValue;
}
