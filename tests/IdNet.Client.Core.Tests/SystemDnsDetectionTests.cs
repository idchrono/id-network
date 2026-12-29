using IdNet.Client.Platform;

namespace IdNet.Tests;

/// <summary>The platform-less seam default of system-DNS detection (plan system-dns #167), the shared half of the
/// divided SystemDnsDetectionTests (spec #621): the per-OS parse/filter sections moved to the three platform test
/// projects; what stays is the interface's own answer when no platform layer is wired.</summary>
public class SystemDnsDetectionTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Platform_Knows_Nothing() => Assert.Empty(((IClientPlatform)NoClientPlatform.Instance).DetectSystemDns()); // the seam's default answer (DIM — reached through the interface)
}
