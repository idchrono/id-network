using IdNet.Client.Mac;

namespace IdNet.Tests;

/// <summary>The macOS root-probe wording of the network-settings reset capability (spec #337), the macOS half of the
/// divided NetworkResetTests (spec #621): MacPlatform's NetworkResetUnavailableReason is the platform's own sentence,
/// asserted through its injectable root probe.</summary>
public sealed class NetworkResetWordingTests
{
    private const string RootReason = "network settings reset needs root — run the client as its service or with sudo";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Platform_Refuses_The_Reset_Without_Elevation() =>
        Assert.Equal(RootReason, new MacPlatform { IsRootProbe = () => false }.NetworkResetUnavailableReason);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Platform_Allows_The_Reset_With_Elevation() =>
        Assert.Null(new MacPlatform { IsRootProbe = () => true }.NetworkResetUnavailableReason);
}
