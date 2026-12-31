using System.Diagnostics;

namespace IdNet.Core.Mesh;

/// <summary>Spec #642: MeshNode's two stats/fragment internals' narrow PUBLIC test-support seam — the only public path
/// to <see cref="MeshNode.FormatStatsHeartbeat"/> (the minute data-plane heartbeat line) and
/// <see cref="MeshNode.FragmentAffinityCount"/> (the fragment pins remembered under the reassembly key). Their users are
/// the Engine-shaped local-egress fixtures of IdNet.Client.Core.Tests (#624's kept grant): those cases steer through
/// Client.Core's IpDomainMap/Gateway fixtures feeding the node's domain-observation and default-route hooks, and the
/// fixtures cannot be referenced from IdNet.Core.Tests without changing their fidelity — the seam replaces the grant
/// instead: both members stay internal, the public surface gains exactly these two guarded reads, and no test project
/// needs an InternalsVisibleTo grant to read them any more (the wider Core-internals boundary is pinned by
/// TestProjectBoundaryGuard at exactly {IdNet.Core.Tests}).</summary>
/// <para>
/// TEST-SUPPORT ONLY, and gated as such: every entry refuses a caller outside a <c>*.Tests</c> assembly, so the seam
/// cannot become a runtime hole — a product assembly reading through it fails loudly here instead. The reads are pure:
/// they move no state and change no behaviour.
/// </para>
public static class MeshNodeTestSupport
{
    /// <summary>Formats the minute data-plane heartbeat line (<see cref="MeshNode.FormatStatsHeartbeat"/>) — the
    /// counters the local-egress tests assert on (reflected, no-peer, no-exit, …) have no other public observable.</summary>
    public static string FormatStatsHeartbeat(MeshNode node, bool tcp)
    {
        RequireTestCaller();
        return node.FormatStatsHeartbeat(tcp);
    }

    /// <summary>The fragment pins remembered under the datagram's reassembly key (<see cref="MeshNode.FragmentAffinityCount"/>)
    /// — the fragment-affinity tests assert the count directly; the member stays internal.</summary>
    public static int? FragmentAffinityCount(MeshNode node)
    {
        RequireTestCaller();
        return node.FragmentAffinityCount;
    }

    /// <summary>The gate: the first stack frame outside this class is the seam's direct caller, and only a test
    /// assembly (<c>*.Tests</c>) may be one — a product assembly calling the seam is the misuse the gate exists for,
    /// and it fails loudly here.</summary>
    private static void RequireTestCaller()
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            var declaring = frame?.GetMethod()?.DeclaringType;
            if (declaring is null || declaring == typeof(MeshNodeTestSupport))
            {
                continue; // frames without an identity, and this seam's own frames (the entry points and this guard)
            }

            var name = declaring.Assembly.GetName().Name;
            if (name is null || !name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"MeshNodeTestSupport is test-support only — {name ?? "an unnamed assembly"} may not call it (test assemblies only)");
            }

            return; // a *.Tests assembly calls the seam — the test-support contract holds
        }

        throw new InvalidOperationException("MeshNodeTestSupport is test-support only — no caller outside the seam found");
    }
}
