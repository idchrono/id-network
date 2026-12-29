using IdNet.Client.Windows;

namespace IdNet.Tests;

/// <summary>The Windows admin-probe wording of the network-settings reset capability (spec #337), the Windows half of
/// the divided NetworkResetTests (spec #621): WinPlatform's NetworkResetUnavailableReason is the platform's own
/// sentence, asserted through its injectable admin probe.</summary>
public sealed class NetworkResetWordingTests
{
    private const string AdminReason = "network settings reset needs administrator rights — run the client as its service or elevated";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Win_Platform_Refuses_The_Reset_Without_Elevation() =>
        Assert.Equal(AdminReason, new WinPlatform { IsAdminProbe = () => false }.NetworkResetUnavailableReason);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Win_Platform_Allows_The_Reset_With_Elevation() =>
        Assert.Null(new WinPlatform { IsAdminProbe = () => true }.NetworkResetUnavailableReason);
}
