using IdNet.Client.Storage;
using IdNet.Core;
using IdNet.Core.Mesh;

namespace IdNet.Client.App;

/// <summary>The <c>--version --verbose</c> block (plan manage-running-client task 06): the bare version line plus
/// four environment facts — config dir, uid, cgroup-v2 availability and routing.json's transport — so a field
/// report quotes the process's whole picture without a reproducer. The bare <c>-v</c> stays the one line it has
/// always been; this block only prints when <c>--verbose</c> trails the version flag.</summary>
internal static class VersionInfo
{
    /// <summary>The same file as <c>LinuxPlatform.CgroupControllersPath</c>, whose existence means the unified
    /// cgroup v2 hierarchy — re-declared here because Core must not reference the Linux project; the value is the
    /// seam between the two, semantics unchanged (exists ⇔ cgroup v2).</summary>
    internal const string CgroupControllersPath = "/sys/fs/cgroup/cgroup.controllers";

    /// <summary>The current run's facts, live.</summary>
    internal static string[] CurrentRun(string binary) =>
        Format(binary, AppVersion.Current, ConfigPaths.Directory, StartupWarnings.EffectiveUid?.ToString() ?? "n/a",
            File.Exists(CgroupControllersPath), RoutingSettings.TransportName(RoutingTransport()));

    /// <summary>The format half, pure so the suite pins the field labels while the values pass through.</summary>
    internal static string[] Format(string binary, string version, string configDir, string uid, bool cgroupV2, string transport) =>
    [
        $"{binary} v{version}",
        $"config dir: {configDir}",
        $"uid: {uid}",
        $"cgroup v2: {(cgroupV2 ? "yes" : "no")}",
        $"transport: {transport}",
    ];

    /// <summary>routing.json's answer for the next connect (plan tcp-data-transport) — read through the host's own
    /// loader rather than duplicating the file shape, with the watcher store disposed right away; a missing or
    /// unreadable file reads as udp, exactly as the connect path sees it.</summary>
    private static DataTransport RoutingTransport()
    {
        using var routing = new RoutingSettings();
        return routing.Transport;
    }
}
