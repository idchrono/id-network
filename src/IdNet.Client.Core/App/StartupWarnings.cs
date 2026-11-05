using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace IdNet.Client.App;

/// <summary>The start-time warning lines of <see cref="ClientHost"/> (plan manage-running-client task 06): one line
/// each, at start only, never during the run — the TUN-capability line (an unprivileged run serves the web UI and
/// every file command fine, but connect will die on EPERM, so the operator learns why at start) and the
/// non-loopback-bind line (the token now guards the UI against the whole network). The wordings and their
/// print/no-print rules are pure so the suite pins them without a kernel; the live half is
/// <see cref="ProbeTunCapability"/>.</summary>
internal static class StartupWarnings
{
    /// <summary>The one capability line — the plan's acceptance wording, verbatim.</summary>
    public const string CapabilityWarningLine = "web UI will run but connect needs root or CAP_NET_ADMIN — sudo or setcap";

    /// <summary>Pure half of the capability rule: the line prints only while the web UI runs AND the probe got no
    /// TUN capability — root/capable runs print nothing, and with <c>--web off</c> the line's premise ("web UI will
    /// run") is false, so it prints nothing either.</summary>
    internal static string? CapabilityWarningFor(bool canGetTun, bool webRunning) =>
        webRunning && !canGetTun ? CapabilityWarningLine : null;

    /// <summary>The non-loopback-bind line (AC: <c>--web-host 0.0.0.0</c> or any non-127.x address): anyone on the
    /// network can reach the UI and the per-run token is the only guard — loopback binds print no line. A host that
    /// does not parse as an IP reads as non-loopback too; the bind itself rejects it before the line could print.</summary>
    internal static string? ExposureWarningFor(string webHost) =>
        IsLoopbackBind(webHost) ? null
            : $"web UI is exposed on the network (bound to {webHost}) — the token guards it";

    /// <summary>True only for <c>127.0.0.1</c>, any other <c>127.0.0.0/8</c> address and <c>::1</c> — everything
    /// else, bind-any (<c>0.0.0.0</c>/<c>::</c>) included, is off-loopback.</summary>
    internal static bool IsLoopbackBind(string webHost) =>
        IPAddress.TryParse(webHost, out var addr)
        && (IPAddress.IsLoopback(addr)
            || (addr.AddressFamily == AddressFamily.InterNetwork && addr.GetAddressBytes()[0] == 127));

    /// <summary>Pure capability decision: root always gets a TUN; an unprivileged process does only with the
    /// effective CAP_NET_ADMIN. The inputs are probe results so the rule is testable without a kernel.</summary>
    internal static bool HasTunCapability(int effectiveUid, bool hasNetAdmin) => effectiveUid == 0 || hasNetAdmin;

    /// <summary>The live probe, run once per start before the web plane comes up. Windows keeps its own elevation
    /// story (plan windows-client-real-service) and reads as capable — nothing here changes; macOS and other Unixes
    /// have no capability set — root only; Linux: euid == 0 or effective CAP_NET_ADMIN (the <c>setcap cap_net_admin+ep</c>
    /// install shape the usage text promises).</summary>
    internal static bool ProbeTunCapability()
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        return EffectiveUid == 0 || (OperatingSystem.IsLinux() && HasEffectiveNetAdmin());
    }

    /// <summary>Unix <c>geteuid()</c>; null on Windows, which has no uid (the verbose version prints <c>n/a</c>).</summary>
    internal static int? EffectiveUid => OperatingSystem.IsWindows() ? null : geteuid();

    [DllImport("libc", SetLastError = true)] private static extern int geteuid();

    // ---- the capability read (Linux) ---------------------------------------------------------------------------
    // The libc P/Invoke shape of LinuxTun (IdNet.Core/Tun/Tun.cs), the kernel contract of capabilities(7): the v3
    // header + two data words (effective bits 0–31, then 32–63); CAP_NET_ADMIN is bit 12.

    private const uint CapVersion3 = 0x20080522;
    private const int CapNetAdmin = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct CapHeader
    {
        public uint Version;
        public int Pid; // 0 = this thread group
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CapData
    {
        public uint Effective;
        public uint Permitted;
        public uint Inheritable;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int syscall(int number, ref CapHeader header, CapData[] data);

    /// <summary>True only when capget answers and says the effective set holds CAP_NET_ADMIN; any failure to even
    /// ask (unknown arch, unexpected errno) reads as NOT capable — the line is advisory, while the real denial at
    /// connect already carries the actionable EPERM text from <see cref="IdNet.Core.Tun.LinuxTun.Describe"/>.</summary>
    private static bool HasEffectiveNetAdmin()
    {
        // SYS_capget numbers: 125 on x86_64 and aarch64 (the asm-generic table), 219 on the legacy in-tree i386/arm tables.
        var sysCapGet = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 or Architecture.Arm64 => 125,
            Architecture.X86 or Architecture.Arm => 219,
            _ => -1,
        };
        if (sysCapGet < 0)
        {
            return false;
        }

        var header = new CapHeader { Version = CapVersion3, Pid = 0 };
        var data = new CapData[2];
        return syscall(sysCapGet, ref header, data) == 0
            && (data[0].Effective & (1u << CapNetAdmin)) != 0;
    }
}
