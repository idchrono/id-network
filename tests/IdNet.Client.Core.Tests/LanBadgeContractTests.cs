using System.Text.Json;
using IdNet.Client.App;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178 task 06: the peer projection the Devices list consumes — <c>sameSubnet</c> (badge) and
/// <c>directActive</c> (tooltip) must ride <c>/api/peers</c> and the peers SSE frame.</summary>
public class LanBadgeContractTests
{
    private static JsonElement View(MeshPeer p) => JsonSerializer.SerializeToElement((object)DesktopApp.PeerView(p));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Peer_View_Carries_The_Lan_Fields()
    {
        var row = View(new MeshPeer("aa", "nas", "10.77.0.9", SameSubnet: true, DirectActive: true));
        Assert.True(row.GetProperty("sameSubnet").GetBoolean());
        Assert.True(row.GetProperty("directActive").GetBoolean());

        var plain = View(new MeshPeer("bb", "vps", "10.77.0.2"));
        Assert.False(plain.GetProperty("sameSubnet").GetBoolean()); // always present — the ui never guesses an absent flag
        Assert.False(plain.GetProperty("directActive").GetBoolean());
    }

    // Plan tcp-badge #186: directEligible (grey badge driver) rides the same projection — always present, true only
    // when the view-model says a direct path is possible.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Peer_View_Carries_Direct_Eligible()
    {
        var eligible = View(new MeshPeer("cc", "laptop", "10.77.0.4", SameSubnet: true, DirectEligible: true));
        Assert.True(eligible.GetProperty("directEligible").GetBoolean());

        var blocked = View(new MeshPeer("dd", "tcp-box", "10.77.0.7", SameSubnet: true, DirectEligible: false));
        Assert.False(blocked.GetProperty("directEligible").GetBoolean()); // present and false — the ui greys the badge, never guesses

        var plain = View(new MeshPeer("ee", "vps", "10.77.0.8"));
        Assert.False(plain.GetProperty("directEligible").GetBoolean()); // false by default, like its siblings
    }
}
