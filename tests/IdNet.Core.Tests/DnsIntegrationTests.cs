using System.Net;
using Xunit;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;

namespace IdNet.Tests;

/// <summary>DNS-by-name end to end (plan T7): a real single-network CoordinationServer behind the embedded DnsServer,
/// with raw control clients as members (each holding a minted per-client record). Covers the full naming chain —
/// registered hostname → sanitized directory name (collision suffix included) → DNS answer. Old configs ask for other
/// network labels under the zone; the resolver ignores that label and serves the one network it hosts.</summary>
public class DnsIntegrationTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dns_Resolves_Members_By_Sanitized_Name()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var dns = new DnsServer(fx.Server, 0);
        dns.Start();
        try
        {
            var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "Alice Laptop", cts.Token);
            using (connA)
            {
                var (connB, regB, rejB, _) = await ControlClient.RegisterAsync(fx, "Bob-PC", cts.Token);
                using (connB)
                {
                    Assert.Null(rejA);
                    Assert.Null(rejB);
                    Assert.NotNull(regA);
                    var alice = regA!;
                    Assert.NotNull(regB);
                    var bob = regB!;

                    // Raw hostnames registered; DNS answers by the SANITIZED labels in the default zone.
                    Assert.Equal(DnsWire.RcodeNoError, ControlClient.DnsQuery(dns, "alice-laptop.default.idnet").Rcode);
                    Assert.Equal(IPAddress.Parse(alice.AssignedIp), Assert.Single(ControlClient.DnsQuery(dns, "alice-laptop.default.idnet").Answers).A);
                    Assert.Equal(IPAddress.Parse(bob.AssignedIp), Assert.Single(ControlClient.DnsQuery(dns, "bob-pc.default.idnet").Answers).A);

                    // An old config that asks under the "work" label still resolves: the zone label is ignored now —
                    // there is exactly one network, so no label can partition it.
                    Assert.Equal(IPAddress.Parse(bob.AssignedIp), Assert.Single(ControlClient.DnsQuery(dns, "bob-pc.work.idnet").Answers).A);

                    // The management plane shows the same (sanitized) labels the DNS zone answers.
                    Assert.Equal("alice-laptop", fx.Server.GetDevices().Single(d => d.Name == "alice-laptop").Name);
                }
            }
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Collision_Suffix_Keeps_Both_Names_Resolvable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var dns = new DnsServer(fx.Server, 0);
        dns.Start();
        try
        {
            // Two DISTINCT per-client records that happen to register under the same display hostname: the directory name
            // (derived from the hostname, not the record) collides, so the later joiner gets the node-id suffix.
            var (conn1, reg1, _, kp1) = await ControlClient.RegisterAsync(fx, "dual", cts.Token);
            using (conn1)
            {
                var (conn2, reg2, _, kp2) = await ControlClient.RegisterAsync(fx, "dual", cts.Token);
                using (conn2)
                {
                    Assert.NotNull(reg1);
                    var first = reg1!;
                    Assert.NotNull(reg2);
                    var second = reg2!;
                    var suffixName = "dual-" + Identity.Display(kp2.Id)[..6];

                    // First joiner keeps the plain name; the second gets the node-id-suffixed one — both resolve.
                    Assert.Equal(IPAddress.Parse(first.AssignedIp), Assert.Single(ControlClient.DnsQuery(dns, "dual.default.idnet").Answers).A);
                    Assert.Equal(IPAddress.Parse(second.AssignedIp), Assert.Single(ControlClient.DnsQuery(dns, suffixName + ".default.idnet").Answers).A);

                    // The device list carries both effective names (what the operator types is what resolves).
                    var names = fx.Server.GetDevices().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
                    Assert.Equal(new HashSet<string>([("dual"), suffixName], StringComparer.Ordinal), names);
                }
            }
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Offline_Member_Stops_Resolving()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var dns = new DnsServer(fx.Server, 0);
        dns.Start();
        try
        {
            var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "carol", cts.Token);
            Assert.NotNull(reg);
            Assert.Equal(DnsWire.RcodeNoError, ControlClient.DnsQuery(dns, "carol.default.idnet").Rcode);

            conn.Close(); // control socket drops -> the server evicts the member (its lease becomes reusable)
            await ControlClient.WaitUntilAsync(
                () => ControlClient.DnsQuery(dns, "carol.default.idnet").Rcode == DnsWire.RcodeNxDomain, cts.Token);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }
}
