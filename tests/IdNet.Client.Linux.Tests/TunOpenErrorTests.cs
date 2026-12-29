using IdNet.Client.Linux;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The end-to-end half of the Linux TUN open-failure message: the message a real <c>CreateTun</c> throws is
/// the errno-translated hint alone — the old blanket "(run as root or grant CAP_NET_ADMIN)" suffix must be gone. The
/// errno→hint map itself (<c>LinuxTun.Describe</c>) is Core's code and its tests live in IdNet.Core.Tests'
/// <c>LinuxTunDescribeTests</c> — spec #624's ownership-by-where-the-code-lives move. Opening a genuinely missing
/// /dev/net/tun needs a module-less host, so that end-to-end case is a manual check.</summary>
public class TunOpenErrorTests
{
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
