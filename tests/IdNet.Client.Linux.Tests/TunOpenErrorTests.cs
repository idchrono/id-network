using IdNet.Client.Linux;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The errno→hint map behind LinuxTun's open/TUNSETIFF failures: on a host without the tun module the
/// device node is missing (ENOENT), so the operator must be pointed at <c>modprobe tun</c>, not at root/capset —
/// the regression this guards is the old hardcoded "need root/CAP_NET_ADMIN?" open-failure message. Opening a
/// genuinely missing /dev/net/tun needs a module-less host, so that end-to-end case is a manual check.</summary>
public class TunOpenErrorTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(2)]   // ENOENT — /dev/net/tun node absent: module (and with it the node) never loaded
    [InlineData(19)]  // ENODEV — module present once but not loaded
    public void MissingDeviceOrModule_PointsAtModprobeTun_NotRoot(int errno)
    {
        var msg = LinuxTun.Describe(errno);

        Assert.Contains("modprobe tun", msg);
        Assert.DoesNotContain("root", msg);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(1, "root")]         // EPERM — no privilege for the TUN ioctl
    [InlineData(13, "permission")]  // EACCES — device node mode denies access
    public void PermissionErrno_StillNamesItsCause(int errno, string expected)
    {
        Assert.Contains(expected, LinuxTun.Describe(errno));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CreateTun_ReportsTheErrnoTranslatedHint_NotTheBlanketRootSuffix()
    {
        if (!OperatingSystem.IsLinux()) { return; } // real Linux platform integration; the suite also runs elsewhere

        string? message = null;
        ITun? tun = null;
        try { tun = new LinuxPlatform().CreateTun(); }
        catch (Exception ex) { message = ex.Message; }
        finally { tun?.Dispose(); }

        if (message is null)
        {
            return; // root runner: the TUN opened, there is no failure message to inspect — don't fake one
        }

        // The message is the errno-translated Describe text alone (this box: ENOENT → "modprobe tun";
        // a node-present unprivileged box: EPERM/EACCES → root/permission) — the blanket root hint
        // CreateTun used to append must be gone, or AC "modprobe tun INSTEAD of the root hint" regresses.
        Assert.DoesNotContain("(run as root or grant CAP_NET_ADMIN)", message);
        Assert.Matches("modprobe tun|need root or CAP_NET_ADMIN|permission denied", message);
    }
}
