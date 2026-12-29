using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS loopback-<c>:53</c> bind ladder (spec #322, AC5): the candidate list, the first-free-address pick,
/// the fallback past a held <c>127.0.0.1</c>, and the named failure when every alias is taken. The ladder is entirely
/// driven through <see cref="MacResolverBind.BindProbeOverride"/>, so no test ever binds <c>:53</c> or depends on this
/// machine's port owners.</summary>
public class MacResolverBindTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Ladder_Is_Plain_Loopback_Then_127_0_0_2_Through_127_0_0_9()
    {
        Assert.Equal(
            ["127.0.0.1", "127.0.0.2", "127.0.0.3", "127.0.0.4", "127.0.0.5", "127.0.0.6", "127.0.0.7", "127.0.0.8", "127.0.0.9"],
            [.. MacResolverBind.Candidates.Select(c => c.ToString())]); // macOS routes all of 127/8 to lo0 — and 127.0.0.53 (mDNSResponder's stub) is deliberately absent
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Free_Plain_Loopback_Wins_Immediately()
    {
        var probes = new List<string>();
        MacResolverBind.BindProbeOverride = endpoint => { probes.Add(endpoint.ToString()); return endpoint.Address.Equals(IPAddress.Loopback); };
        try
        {
            var selection = MacResolverBind.Select();

            Assert.Equal(IPAddress.Loopback, selection.Address);
            Assert.False(selection.IsMarkerAlias); // no alias exists on macOS — nothing must be removed at teardown
            Assert.False(selection.ReuseAddress); // a plain bind: macOS does not let a wildcard holder and a specific bind coexist
            Assert.Equal(["127.0.0.1:53"], probes); // the ladder stops at the first success — the later aliases are never probed
        }
        finally { MacResolverBind.BindProbeOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Held_Loopback_Falls_To_The_Next_Alias()
    {
        var probes = new List<string>();
        MacResolverBind.BindProbeOverride = endpoint => { probes.Add(endpoint.ToString()); return endpoint.Address.Equals(IPAddress.Parse("127.0.0.2")); };
        try
        {
            var selection = MacResolverBind.Select(53);

            Assert.Equal(IPAddress.Parse("127.0.0.2"), selection.Address); // the first free alias — this is what the system DNS will point at
            Assert.False(selection.IsMarkerAlias);
            Assert.False(selection.ReuseAddress);
            Assert.Equal(["127.0.0.1:53", "127.0.0.2:53"], probes);
        }
        finally { MacResolverBind.BindProbeOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Non_Default_Port_Rides_Through_Every_Attempt()
    {
        var probes = new List<string>();
        MacResolverBind.BindProbeOverride = endpoint => { probes.Add(endpoint.ToString()); return endpoint.Address.Equals(IPAddress.Parse("127.0.0.3")); };
        try
        {
            var selection = MacResolverBind.Select(5353);

            Assert.Equal(IPAddress.Parse("127.0.0.3"), selection.Address);
            Assert.Equal(["127.0.0.1:5353", "127.0.0.2:5353", "127.0.0.3:5353"], probes); // the engine's test port shape — the ladder never hardcodes 53
        }
        finally { MacResolverBind.BindProbeOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void All_Nine_Held_Throws_The_Named_Reason_And_Changes_Nothing()
    {
        var probes = new List<string>();
        MacResolverBind.BindProbeOverride = endpoint => { probes.Add(endpoint.ToString()); return false; };
        try
        {
            var ex = Assert.Throws<Exception>(() => MacResolverBind.Select(53));

            Assert.Contains("loopback :53 is taken on every alias", ex.Message); // the exact reason the spec names — the session degrades on it
            foreach (var candidate in MacResolverBind.Candidates)
            {
                Assert.Contains($"{candidate}:53", ex.Message); // every attempt is listed, so the diagnosis names this host's port owners
            }

            Assert.Equal(9, probes.Count); // the ladder changed nothing: it probes, and fails — no alias, no command, no state
        }
        finally { MacResolverBind.BindProbeOverride = null; }

        MacResolverBind.BindProbeOverride = _ => false;
        try { Assert.Contains(":5353", Assert.Throws<Exception>(() => MacResolverBind.Select(5353)).Message); } // the port actually used, not a hardcoded 53
        finally { MacResolverBind.BindProbeOverride = null; }
    }
}
