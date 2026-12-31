using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Dns;

/// <summary>Spec #642: the DoH client's narrow PUBLIC test-support seam — the only public path to <see cref="DohClient"/>'s
/// internal handler ctor, which stands an injected message handler in for the provider (no sockets, no marks). Its users
/// are the Engine DNS-egress tests of IdNet.Client.Core.Tests (#624's kept grant): the Engine/MeshServerFixture subjects
/// cannot be referenced from IdNet.Core.Tests, so relocating those tests would rewrite their provider plumbing — the
/// seam replaces the grant instead: the ctor stays internal, the public surface gains exactly this one guarded factory,
/// and no test project needs an InternalsVisibleTo grant to build a handler-backed client any more (the wider
/// Core-internals boundary is pinned by TestProjectBoundaryGuard at exactly {IdNet.Core.Tests}).</summary>
/// <para>
/// TEST-SUPPORT ONLY, and gated as such: the entry refuses a caller outside a <c>*.Tests</c> assembly, so the seam cannot
/// become a runtime hole — a product assembly wiring it in fails loudly here instead of silently standing a handler in
/// for the provider. A test that wants real sockets rides the public ctor's own parameters — never this class.
/// </para>
public static class DohTestSupport
{
    /// <summary>Builds a <see cref="DohClient"/> whose provider is the injected message handler — the internal ctor's
    /// contract (no sockets, no marks), reachable from a test assembly without an InternalsVisibleTo grant. Production
    /// never goes through here; the public ctor stays the product's path.</summary>
    public static DohClient CreateWithHandler(string url, TimeSpan timeout, int retries, bool useSocketMark, Action<string>? diag, HttpMessageHandler? handler,
        Func<Socket, bool>? protectSocket = null, IReadOnlyList<IPAddress>? pinnedAddresses = null)
    {
        RequireTestCaller();
        return new DohClient(url, timeout, retries, useSocketMark, diag, handler, protectSocket, pinnedAddresses);
    }

    /// <summary>The gate: the first stack frame outside this class is the seam's direct caller, and only a test
    /// assembly (<c>*.Tests</c>) may be one — a product assembly calling the seam is the misuse the gate exists for,
    /// and it fails loudly here instead of standing a handler in for the provider at runtime.</summary>
    private static void RequireTestCaller()
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            var declaring = frame?.GetMethod()?.DeclaringType;
            if (declaring is null || declaring == typeof(DohTestSupport))
            {
                continue; // frames without an identity, and this seam's own frames (the entry point and this guard)
            }

            var name = declaring.Assembly.GetName().Name;
            if (name is null || !name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"DohTestSupport is test-support only — {name ?? "an unnamed assembly"} may not call it (test assemblies only)");
            }

            return; // a *.Tests assembly calls the seam — the test-support contract holds
        }

        throw new InvalidOperationException("DohTestSupport is test-support only — no caller outside the seam found");
    }
}
