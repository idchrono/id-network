using System.Diagnostics;

namespace IdNet.Core.Updates;

/// <summary>Spec #624: the update feed's narrow PUBLIC test-support seam — the only public path to the two test hooks
/// <see cref="UpdateFeeds"/> and <see cref="UpdateHttp"/> keep internal: the release-key override (the suite cannot
/// sign with the real release seed — it never ships — so official-feed manifests are signed with a stand-in test key
/// pair) and the feed guard (since spec #461 every client checks the official feed from its first start, so the test
/// suite keeps every app it builds off the real feed). Before this seam both hooks were INTERNAL to IdNet.Core, which
/// forced an InternalsVisibleTo grant from Core into every test project that builds an app (#621's seven mapped
/// grants); the seam replaces those grants — the hooks stay internal, the product's public surface gains exactly these
/// two guarded methods, and because the seam is public no test project needs an InternalsVisibleTo grant to reach the
/// feed's two hooks any more (the wider Core-internals boundary is a separate invariant pinned by
/// TestProjectBoundaryGuard: spec #642 narrowed it to exactly {IdNet.Core.Tests}, the former cross-project sites now
/// riding their own guarded test-support seams).</summary>
/// <para/>
/// TEST-SUPPORT ONLY, and gated as such: every entry point refuses a caller outside a <c>*.Tests</c> assembly, so the
/// seam cannot become a runtime hole — a product assembly wiring it in fails loudly here instead of silently overriding
/// the feed's trust anchor. Hermeticity of a feed a test WANTS to serve rides the existing public seams
/// (<see cref="UpdateHttp.FetchManifestAsync"/>'s <c>handler</c> parameter, or the caller's own manifest-fetcher
/// seam) — never this class.
public static class UpdateTestSupport
{
    /// <summary>Swaps the key the official feed verifies manifests against for a stand-in test key: the suite's shared
    /// key pair signs its official-feed manifests with it, and the real release seed never ships. Production never goes
    /// through here — <see cref="UpdateFeeds.ReleasePublicKeyHex"/> keeps answering the built-in key until a test
    /// assembly calls this.</summary>
    public static void UseTestReleaseKey(string publicKeyHex)
    {
        RequireTestCaller();
        UpdateFeeds.ReleasePublicKeyHexOverride = publicKeyHex;
    }

    /// <summary>Installs the suite's hermeticity guard: every fetch of the official feed root answers
    /// <paramref name="reason"/> instead of touching the network — the refusal stands in for a network failure under
    /// <see cref="UpdateHttp.FetchManifestAsync"/>'s silent contract. The suite's module initializer uses it to keep
    /// every app it builds off the real feed.</summary>
    public static void RefuseOfficialFeed(string reason)
    {
        RequireTestCaller();
        UpdateHttp.FetchGuard = url => url.StartsWith(UpdateFeeds.OfficialRoot, StringComparison.Ordinal) ? reason : null;
    }

    /// <summary>The gate: the first stack frame outside this class is the seam's direct caller, and only a test
    /// assembly (<c>*.Tests</c>) may be one — a product assembly calling the seam is the misuse the gate exists for,
    /// and it fails loudly here instead of overriding the feed's trust anchor at runtime.</summary>
    private static void RequireTestCaller()
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            var declaring = frame?.GetMethod()?.DeclaringType;
            if (declaring is null || declaring == typeof(UpdateTestSupport))
            {
                continue; // frames without an identity, and this seam's own frames (the entry points and this guard)
            }

            var name = declaring.Assembly.GetName().Name;
            if (name is null || !name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"UpdateTestSupport is test-support only — {name ?? "an unnamed assembly"} may not call it (test assemblies only)");
            }

            return; // a *.Tests assembly calls the seam — the test-support contract holds
        }

        throw new InvalidOperationException("UpdateTestSupport is test-support only — no caller outside the seam found");
    }
}
