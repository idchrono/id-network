using IdNet.Client.Linux;

namespace IdNet.Tests;

/// <summary>The Linux root-probe wording of the network-settings reset capability (spec #337), the Linux half of the
/// divided NetworkResetTests (spec #621): LinuxPlatform's NetworkResetUnavailableReason is the platform's own sentence,
/// asserted through its injectable root probe.</summary>
public sealed class NetworkResetWordingTests
{
    private const string RootReason = "network settings reset needs root — run the client as its service or with sudo";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Platform_Refuses_The_Reset_Without_Elevation() =>
        Assert.Equal(RootReason, new LinuxPlatform { IsRootProbe = () => false }.NetworkResetUnavailableReason);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Linux_Platform_Allows_The_Reset_With_Elevation() =>
        Assert.Null(new LinuxPlatform { IsRootProbe = () => true }.NetworkResetUnavailableReason);
}
