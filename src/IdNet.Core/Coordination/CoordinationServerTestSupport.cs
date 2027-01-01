using System.Diagnostics;

namespace IdNet.Core.Coordination;

/// <summary>Spec #642: CoordinationServer's accept-call test seam's narrow PUBLIC test-support entry — the missing-tun
/// proof of IdNet.Server.Tests counts the accepted TCP connections to prove a node that lost its TUN never attempts a
/// join, and <see cref="CoordinationServer.AcceptCall"/> is the only observable of that count (#624's kept grant: the
/// proof's subject, EmbeddedServerNode, is Server's code and cannot be referenced from IdNet.Core.Tests, and the accept
/// call has no public observable — an event-based alternative would prove a different statement). The seam replaces the
/// grant instead: the property stays internal, the public surface gains exactly this one guarded entry, and no test
/// project needs an InternalsVisibleTo grant to count accepts any more (the wider Core-internals boundary is pinned by
/// TestProjectBoundaryGuard at exactly {IdNet.Core.Tests}).</summary>
/// <para>
/// TEST-SUPPORT ONLY, and gated as such: the entry refuses a caller outside a <c>*.Tests</c> assembly, so the seam
/// cannot become a runtime hole — a product assembly wrapping the accept call fails loudly here instead. The wrap only
/// COUNTS: the real accept still runs for every connection, and production never touches the property.
/// </para>
public static class CoordinationServerTestSupport
{
    /// <summary>Wraps the server's accept call so every accepted connection invokes <paramref name="onAccept"/> first
    /// (the proof's counter) and the real accept then runs unchanged — the counter is the test's own, so it can reset
    /// the count mid-test.</summary>
    public static void CountAccepts(CoordinationServer server, Action onAccept)
    {
        RequireTestCaller();
        var realAccept = server.AcceptCall;
        server.AcceptCall = ct =>
        {
            onAccept();
            return realAccept(ct);
        };
    }

    /// <summary>The gate: the first stack frame outside this class is the seam's direct caller, and only a test
    /// assembly (<c>*.Tests</c>) may be one — a product assembly calling the seam is the misuse the gate exists for,
    /// and it fails loudly here instead of wrapping the accept call at runtime.</summary>
    private static void RequireTestCaller()
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            var declaring = frame?.GetMethod()?.DeclaringType;
            if (declaring is null || declaring == typeof(CoordinationServerTestSupport))
            {
                continue; // frames without an identity, and this seam's own frames (the entry point and this guard)
            }

            var name = declaring.Assembly.GetName().Name;
            if (name is null || !name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CoordinationServerTestSupport is test-support only — {name ?? "an unnamed assembly"} may not call it (test assemblies only)");
            }

            return; // a *.Tests assembly calls the seam — the test-support contract holds
        }

        throw new InvalidOperationException("CoordinationServerTestSupport is test-support only — no caller outside the seam found");
    }
}
