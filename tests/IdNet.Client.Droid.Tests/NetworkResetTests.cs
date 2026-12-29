using IdNet.Client.Droid;

namespace IdNet.Tests;

/// <summary>Spec #337 F3: the phone's own capability sentence lives in an Android-free file (NetworkResetWhy.cs,
/// linked into this project), so the desktop-only wording is pinned here — the Droid half of the divided
/// NetworkResetTests (spec #621); the shared reset sequence lives in IdNet.Client.Core.Tests.</summary>
public sealed class NetworkResetTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Android_Refuses_The_Reset_With_The_Pure_Desktop_Only_Sentence()
    {
        Assert.False(string.IsNullOrWhiteSpace(NetworkResetWhy.DesktopOnly));
        Assert.Contains("desktop-only", NetworkResetWhy.DesktopOnly, StringComparison.Ordinal);
        Assert.Contains("VpnService owns the tunnel routes", NetworkResetWhy.DesktopOnly, StringComparison.Ordinal);
    }
}
