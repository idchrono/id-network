using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>Spec #642: PfAnchor.DefaultTempDirectory's narrow PUBLIC test-support seam — the only public path to the
/// internal helper that resolves the pf rules' temp directory (<c>$XDG_CONFIG_HOME/idnet</c>, else <c>~/.config/idnet</c>).
/// Its user is the root-pin test of IdNet.Client.Mac.Tests (#624's kept grant): that test's claim is the macOS root pin
/// moves EVERY config consumer — pf's temp directory among them — and the pin (MacPlatform.PinRootConfigHome) is
/// Client.Mac's code, so the test cannot move to IdNet.Core.Tests without losing the claim, and the member stays
/// internal because its only production caller (<see cref="PfAnchor.Apply"/>) is internal too. The seam replaces the
/// grant instead: the member stays internal, the public surface gains exactly this one guarded read, and no test project
/// needs an InternalsVisibleTo grant to read it any more (the wider Core-internals boundary is pinned by
/// TestProjectBoundaryGuard at exactly {IdNet.Core.Tests}).</summary>
/// <para>
/// TEST-SUPPORT ONLY, and gated as such: the entry refuses a caller outside a <c>*.Tests</c> assembly, so the seam
/// cannot become a runtime hole — a product assembly reading through it fails loudly here instead. The read is pure:
/// it resolves the path from the environment and touches nothing.
/// </para>
public static class PfAnchorTestSupport
{
    /// <summary>The client config directory pf's rules files go in (<see cref="PfAnchor.DefaultTempDirectory"/>) — the
    /// root-pin test's pf-temp-dir consumer assertion; the member stays internal (only <see cref="PfAnchor.Apply"/>
    /// needs it, and that is internal too).</summary>
    public static string DefaultTempDirectory()
    {
        RequireTestCaller();
        return PfAnchor.DefaultTempDirectory();
    }

    /// <summary>The gate: the first stack frame outside this class is the seam's direct caller, and only a test
    /// assembly (<c>*.Tests</c>) may be one — a product assembly calling the seam is the misuse the gate exists for,
    /// and it fails loudly here.</summary>
    private static void RequireTestCaller()
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            var declaring = frame?.GetMethod()?.DeclaringType;
            if (declaring is null || declaring == typeof(PfAnchorTestSupport))
            {
                continue; // frames without an identity, and this seam's own frames (the entry point and this guard)
            }

            var name = declaring.Assembly.GetName().Name;
            if (name is null || !name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"PfAnchorTestSupport is test-support only — {name ?? "an unnamed assembly"} may not call it (test assemblies only)");
            }

            return; // a *.Tests assembly calls the seam — the test-support contract holds
        }

        throw new InvalidOperationException("PfAnchorTestSupport is test-support only — no caller outside the seam found");
    }
}
