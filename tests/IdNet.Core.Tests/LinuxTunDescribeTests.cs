using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>The errno→hint map behind LinuxTun's open/TUNSETIFF failures: on a host without the tun module the
/// device node is missing (ENOENT), so the operator must be pointed at <c>modprobe tun</c>, not at root/capset —
/// the regression this guards is the old hardcoded "need root/CAP_NET_ADMIN?" open-failure message. Spec #624:
/// <see cref="LinuxTun.Describe"/> is <c>IdNet.Core</c> code (the TUN implementation lives in Core), so the map's
/// tests moved here from IdNet.Client.Linux.Tests (ownership by where the code lives) — the end-to-end CreateTun
/// message check, whose subject is the Client.Linux platform, stays there.</summary>
public class LinuxTunDescribeTests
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
}
