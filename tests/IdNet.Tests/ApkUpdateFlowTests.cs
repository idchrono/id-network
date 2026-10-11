using System.IO;
using System.Security.Cryptography;
using IdNet.Client.Droid;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>Pure Android APK update logic (plan client-auto-update, task 13): src/IdNet.Client.Droid/ApkUpdate.cs is linked into this
/// project (Android-free by design) so the offer selection, SHA-256 verification and install-intent inputs run on the host test runner.
/// Mirrors UpdateServiceTests' fixture style — pinned stamps for the newer/equal/older matrix + hash helpers over in-memory bytes; the real-device
/// install dialog flow stays on the manual-checks list.</summary>
public class ApkUpdateFlowTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";

    private static UpdateAnnouncement MakeAnnouncement(string version, params (string Platform, string Sha)[] artifacts) => new()
    {
        Version = version,
        BaseUrl = "http://203.0.113.7:8789/downloads/", // the server's endpoint always ends with /downloads/ — the url appends <version>/<file> after it
        Artifacts = artifacts.ToDictionary(a => a.Platform, a => a.Sha),
    };

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- offer selection (announcement → this app's APK offer) -------------------------------------------------

    [Fact]
    public void Newer_Stamp_And_Android_Entry_Become_An_Offer()
    {
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var offer = ApkUpdate.SelectOffer(MakeAnnouncement(Newer, ("linux-x64", "ff"), ("android", sha)), Current);

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
        Assert.Equal(sha, offer.Sha256); // the ANDROID entry's hash — not another platform's
        Assert.Equal($"http://203.0.113.7:8789/downloads/{Newer}/idnet-android.apk", offer.Url); // deploy layout (scripts/build.sh): <base>/<version>/idnet-android.apk

        var noSlash = ApkUpdate.SelectOffer(new UpdateAnnouncement
        {
            Version = Newer,
            BaseUrl = "http://203.0.113.7:8789/downloads",
            Artifacts = new Dictionary<string, string> { ["android"] = sha },
        }, Current); // a base WITHOUT the trailing slash must not produce a doubled or missing separator (same rule as desktop's BuildDownloadUrl)
        Assert.Equal($"http://203.0.113.7:8789/downloads/{Newer}/idnet-android.apk", noSlash!.Url);
    }

    [Fact]
    public void Equal_Older_Or_Missing_Android_Entry_Stays_Silently_Up_To_Date()
    {
        Assert.Null(ApkUpdate.SelectOffer(null, Current));                                                            // server publishes nothing → null announcement
        Assert.Null(ApkUpdate.SelectOffer(MakeAnnouncement(Newer, ("linux-x64", "aa"), ("win-x64", "bb")), Current));  // newer artifacts exist — none for android
        Assert.Null(ApkUpdate.SelectOffer(MakeAnnouncement(Current, ("android", "aa")), Current));                     // equal stamp: never reinstall the same build
        Assert.Null(ApkUpdate.SelectOffer(MakeAnnouncement(Older, ("android", "aa")), Current));                       // older stamp: never downgrade
        Assert.Null(ApkUpdate.SelectOffer(MakeAnnouncement(Newer, ("android", "")), Current));                         // present-but-empty hash is not an offer — nothing to verify against

        var dev = ApkUpdate.SelectOffer(MakeAnnouncement(Newer, ("android", "aa")), "dev"); // unstamped dev build: always offered a real stamp (AppVersion rule)
        Assert.NotNull(dev);
    }

    [Fact]
    public void Android_Artifact_Contract_Matches_The_Deploy_Layout()
    {
        Assert.Equal("android", ApkUpdate.PlatformKey);                 // the announcement key task 05/07 publish generically
        Assert.Equal("idnet-android.apk", ApkUpdate.ApkFileName);       // scripts/build.sh: artifacts/idnet-android.apk → <dl-dir>/<stamp>/idnet-android.apk
    }

    // ---- hash verification (bytes + expected announcement hash → ok / mismatch) ---------------------------------

    [Fact]
    public void Sha256_Verification_Accepts_Matching_Rejects_Tampered()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }; // stand-in APK payload — the check is content-agnostic

        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(bytes), Sha(bytes)));                       // ok: digest of exactly these bytes
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(bytes), Sha([1, 2, 3, 4, 5, 6, 7, 9])));   // mismatch: one byte swapped on the unauthenticated download → abort
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(), Sha(Array.Empty<byte>())));               // empty artifact verifies against its own digest (a truncated body still mismatches a real hash)

        var upper = Sha(bytes).ToUpperInvariant();
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(bytes), $"  {upper}  "));                   // hex case + surrounding whitespace tolerated (same leniency as desktop's check)

        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(bytes), ""));                               // no expectation is NEVER a pass
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(bytes), "   "));
    }

    [Fact]
    public void Sha256_Mismatch_Is_Detected_Across_Boundary_Sized_Inputs()
    {
        var big = new byte[100_000]; // larger than any internal block size — the hash covers the WHOLE stream, not a prefix
        Random.Shared.NextBytes(big);
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(big), Sha(big)));

        big[^1] ^= 0xFF; // flip the LAST byte: only a full-stream hash notices
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(big), Sha([.. big[..^1], (byte)(big[^1] ^ 0xFF)])));
    }

    // ---- install intent inputs (assertable without a device; the system dialog itself stays manual-checks) ---------

    [Fact]
    public void Install_Intent_Spec_Carries_Provider_Uri_Mime_And_Grant_Flag()
    {
        var spec = ApkUpdate.ForInstall("idnet-update-2099.12.31.235959.apk");

        Assert.Equal("android.intent.action.INSTALL_PACKAGE", spec.Action); // API 22+ action: accepts content:// URIs directly — no silent install path exists
        Assert.Equal($"content://{ApkUpdate.ProviderAuthority}/idnet-update-2099.12.31.235959.apk", spec.UriString); // served by IdnetUpdateProvider; file:// would throw FileUriExposedException since API 24
        Assert.Equal("application/vnd.android.package-archive", spec.MimeType);
        Assert.NotEqual(0, spec.Flags & ApkUpdate.GrantReadUriPermissionFlag); // the installer may only read our non-exported provider through this grant

        Assert.Equal("network.idnet.app.updates", ApkUpdate.ProviderAuthority);          // pinned: matches IdnetUpdateProvider's registered authority (the APK's manifest identity)
        Assert.Equal(1 << 26, ApkUpdate.GrantReadUriPermissionFlag);                      // Intent.FLAG_GRANT_READ_URI_PERMISSION = 0x1 << 26 — literal so the host can assert it without Android bindings
    }

    [Fact]
    public void Install_Intent_Uri_Name_Tracks_The_Staged_File_Served_By_The_Provider()
    {
        // The provider resolves URIs by LAST PATH SEGMENT against its single served file — a spec built from the staged name must match it exactly.
        var staged = Path.Combine("/data/user/0/network.idnet.app/files", "idnet-update-2099.12.31.235959.apk");
        var spec = ApkUpdate.ForInstall(Path.GetFileName(staged));

        Assert.StartsWith($"content://{ApkUpdate.ProviderAuthority}/", spec.UriString);
        Assert.Equal("idnet-update-2099.12.31.235959.apk", Uri.UnescapeDataString(spec.UriString.Split('/').Last())); // no path traversal: exactly one segment under the authority, named after the staged file
    }
}
