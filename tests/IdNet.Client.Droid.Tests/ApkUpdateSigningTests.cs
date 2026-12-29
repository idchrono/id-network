using IdNet.Client.Droid;

using IdNet.Core.Protocol;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #210, the Android mirror of the desktop offer gate: the pure half of the APK flow (linked <c>ApkUpdate.VerifyOffer</c>)
/// runs the SAME shared decision as UpdateService — an announcement that vouches for this exact root must not contradict the offer
/// (version or android hash), a root it does not vouch for needs the manifest signed by the profile's pinned key, and neither vouch
/// rejects fail-closed. UpdateFlow.CheckAsync feeds this gate and routes rejections to its RejectOffer (device-side install path stays
/// on the manual-checks list); every message here is desktop's tone — the source may have been tampered with; nothing was downloaded.</summary>
public class ApkUpdateSigningTests
{
    private const string Current = "2026.01.01.000000"; // same pinned stamps as ApkUpdateOffMeshTests
    private const string Newer = "2099.12.31.235959";
    private const string Base = "https://dl.example.test/downloads";
    private const string Sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    private static UpdateAnnouncement Announcement(string version, string sha, string? baseUrl = null) => new()
    {
        Version = version,
        BaseUrl = baseUrl ?? Base + "/", // the announcement vouches for exactly its own root
        Artifacts = new Dictionary<string, string> { [ApkUpdate.PlatformKey] = sha },
    };

    /// <summary>The flow's decision path as the pure host-compiled half runs it: select the android offer, then gate it. Non-null return = the
    /// rejection UpdateFlow.CheckAsync would hand RejectOffer instead of landing the offer (pre-download never starts).</summary>
    private static string? Gate(string json, UpdateAnnouncement? announcement, string? pinnedKeyHex)
    {
        var offer = ApkUpdate.SelectOfferFromManifest(json, Base, Current);
        Assert.NotNull(offer); // every gate case starts from a real offer — selection is pinned by ApkUpdateOffMeshTests
        return ApkUpdate.VerifyOffer(json, Base, offer!, announcement, pinnedKeyHex);
    }

    // ---- the signature layer (no announcement speaks of this root) ----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Signed_And_Pinned_Lands_The_Offer_Unsigned_Rejects_Naming_The_Signature()
    {
        var signed = TestManifests.SignedJson(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));
        Assert.Null(Gate(signed, null, TestManifests.PinnedHex)); // signed by the pinned key, nothing contradicts — offer lands, pre-download kicks as before

        var unsigned = TestManifests.Json(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));
        var rejection = Gate(unsigned, null, TestManifests.PinnedHex);
        Assert.NotNull(rejection); // same manifest, no signature: rejected
        Assert.Contains("carries no update signature", rejection, StringComparison.Ordinal);
        Assert.Contains("nothing was downloaded", rejection, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wrong_Pinned_Key_And_Corrupt_Signature_Reject_Like_The_Signature_Simply_Not_Being_There()
    {
        var signed = TestManifests.SignedJson(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));
        var foreignPin = UpdateSigning.PublicHex(Convert.FromHexString(new string('f', 64))); // a valid key from another server's seed

        Assert.Contains("does not verify against the built-in release key", Gate(signed, null, foreignPin), StringComparison.Ordinal);

        var i = signed.IndexOf("\"signature\":\"", StringComparison.Ordinal) + "\"signature\":\"".Length + 5; // flip one hex digit of the signature itself
        var corrupt = signed.Substring(0, i) + (signed[i] == 'a' ? 'b' : 'a') + signed.Substring(i + 1);
        Assert.Contains("does not verify against the built-in release key", Gate(corrupt, null, TestManifests.PinnedHex), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Release_Key_Fails_Closed_Naming_The_Missing_Key()
    {
        var signed = TestManifests.SignedJson(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha)); // even a signed document proves nothing without a key to check it against
        var rejection = Gate(signed, null, null);
        Assert.NotNull(rejection);
        Assert.Contains("no release key is built into this build", rejection, StringComparison.Ordinal);
        Assert.Contains("nothing was downloaded", rejection, StringComparison.Ordinal);
    }

    // ---- the announcement layer (a vouching announcement outranks any signature — same layer order as desktop) ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Matching_Announcement_Lands_An_Unsigned_Manifest_As_Usual()
    {
        var unsigned = TestManifests.Json(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));
        Assert.Null(Gate(unsigned, Announcement(Newer, Sha), null)); // the connected server vouches for this exact root, version and hash — the normal offer path is untouched (AC: pre-download kicks as before)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Announcement_Contradicting_Version_Or_Hash_Rejects_Even_A_Signed_Manifest()
    {
        var signed = TestManifests.SignedJson(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));

        var versioned = Gate(signed, Announcement("2098.01.01.000000", Sha), TestManifests.PinnedHex); // same root, another version spoken of
        Assert.NotNull(versioned);
        Assert.Contains("rejected:", versioned, StringComparison.Ordinal);
        Assert.Contains("the source may have been tampered with", versioned, StringComparison.Ordinal);

        var hashed = Gate(signed, Announcement(Newer, "f00d"), TestManifests.PinnedHex); // same root and version, another android hash
        Assert.NotNull(hashed);
        Assert.Contains("sha256 mismatch between", hashed, StringComparison.Ordinal); // desktop's exact hash-conflict tone (shared engine)
        Assert.Contains("(f00d)", hashed, StringComparison.Ordinal);                    // names the ANNOUNCED hash
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Announcement_For_Another_Root_Vouches_Nothing_And_The_Signature_Layer_Rules()
    {
        var signed = TestManifests.SignedJson(Newer, (ApkUpdate.PlatformKey, ApkUpdate.ApkFileName, Sha));
        Assert.Null(Gate(signed, Announcement(Newer, Sha, baseUrl: "http://203.0.113.7:8789/downloads/"), TestManifests.PinnedHex)); // it vouches for the server's own root only — the signature still lands this manual source
        Assert.NotNull(Gate(signed, Announcement(Newer, Sha, baseUrl: "http://203.0.113.7:8789/downloads/"), null));                  // and without a pin the same document fails closed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Corrupt_Manifest_Never_Reaches_Landing_Even_Through_The_Defensive_Wrapper()
    {
        var offer = new ApkUpdate.Offer(Newer, Sha, $"{Base}/{Newer}/idnet-client-android.apk"); // selection would have answered null — the wrapper still refuses to trust it
        Assert.Contains("corrupt", ApkUpdate.VerifyOffer("{ this is not json", Base, offer, null, TestManifests.PinnedHex), StringComparison.Ordinal);
    }
}
