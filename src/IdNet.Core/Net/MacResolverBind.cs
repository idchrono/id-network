using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The macOS loopback-<c>:53</c> bind-fallback ladder (spec #322, Approach §1 / AC5): a network service's DNS
/// list carries no port, so a redirecting resolver MUST hold <c>:53</c> — and something else may already own it. macOS
/// routes all of 127/8 to <c>lo0</c>, so NO alias has to be created: <see cref="Select"/> tries plain
/// <c>127.0.0.1:&lt;port&gt;</c>, then <c>127.0.0.2</c>..<c>127.0.0.9:&lt;port&gt;</c>, and the first free address wins.
/// <c>127.0.0.53</c> is deliberately NOT a candidate: it is mDNSResponder's own stub address on macOS, and answering
/// from it would feed the stub's queries back into itself.
/// <para/>
/// The answer is <see cref="WinResolverBind.Selection"/> — the exact shape the engine's <c>ResolverBindSelector</c>
/// already consumes — with <c>IsMarkerAlias: false</c> (no alias exists to remove) and <c>ReuseAddress: false</c>
/// (macOS keeps a wildcard holder and a specific-address bind in mutual conflict, so reuse buys nothing here and the
/// resolver would bind with an option the probe never proved). The public surface of <see cref="WinResolverBind"/> is
/// unchanged — this is a second producer of its record, not a new abstraction.
/// <para/>
/// All nine candidates taken throws with the named reason (<c>loopback :53 is taken on every alias</c>, the port actually
/// used included) plus every attempt; the engine's existing failure path degrades on it. Selection changes nothing:
/// no alias is added, no command runs, no state is written. Probes are THROWAWAY UDP binds, closed immediately — the
/// real bind comes moments later from <see cref="Dns.DnsServer"/> with the same address, exactly like the Windows
/// chain's probe/real-bind split. <see cref="BindProbeOverride"/> keeps the ladder entirely off this machine's port
/// owners, so tests never bind <c>:53</c>.</summary>
public static class MacResolverBind
{
    /// <summary>The ladder, in attempt order: plain loopback first, then 127.0.0.2..127.0.0.9. 127.0.0.53 is excluded —
    /// mDNSResponder's stub owns it.</summary>
    internal static readonly IPAddress[] Candidates =
    [
        IPAddress.Parse("127.0.0.1"),
        IPAddress.Parse("127.0.0.2"),
        IPAddress.Parse("127.0.0.3"),
        IPAddress.Parse("127.0.0.4"),
        IPAddress.Parse("127.0.0.5"),
        IPAddress.Parse("127.0.0.6"),
        IPAddress.Parse("127.0.0.7"),
        IPAddress.Parse("127.0.0.8"),
        IPAddress.Parse("127.0.0.9"),
    ];

    /// <summary>Test hook: replaces the live UDP bind probe (null in production, where the throwaway socket below
    /// answers). <c>endpoint → could bind</c> — fakes script which ladder step wins, so CI never binds :53 and never
    /// depends on this machine's port owners. Same posture as the Windows chain's seam.</summary>
    internal static Func<IPEndPoint, bool>? BindProbeOverride;

    /// <summary>Pick the loopback address a redirecting resolver can actually hold <paramref name="port"/> on — the class
    /// docs' ladder, in order. Throws with every attempt listed when all nine are taken; the caller (Engine) routes that
    /// into its existing degrade/log paths. OS-neutral by design: production calls it on macOS only (the engine gate),
    /// and tests drive it anywhere.</summary>
    public static WinResolverBind.Selection Select(int port = MacDnsOverride.OverridePort)
    {
        var attempts = new List<string>();
        foreach (var candidate in Candidates)
        {
            if (Probe(new IPEndPoint(candidate, port)))
            {
                return new WinResolverBind.Selection(candidate, IsMarkerAlias: false, ReuseAddress: false); // the first free alias — nothing was created, nothing must be removed
            }

            attempts.Add($"{candidate}:{port} (in use)");
        }

        throw new Exception($"loopback :{port} is taken on every alias — tried: {string.Join("; ", attempts)}");
    }

    /// <summary>One bind attempt: seam-dispatched (production = the throwaway socket below, fakes script the answer).</summary>
    private static bool Probe(IPEndPoint endpoint) => (BindProbeOverride ?? RealProbe)(endpoint);

    private static bool RealProbe(IPEndPoint endpoint)
    {
        try
        {
            // A plain UDP bind exactly as DnsServer's own would be (macOS: no reuse option) — closed immediately; the
            // real bind follows from DnsServer with the same address.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(endpoint);
            return true;
        }
        catch (SocketException) { return false; } // in use / not available — this step lost, the next candidate tries
    }
}
