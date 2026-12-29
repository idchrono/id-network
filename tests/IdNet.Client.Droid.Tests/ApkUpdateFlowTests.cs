using System.IO;
using System.Security.Cryptography;
using IdNet.Client.Droid;

namespace IdNet.Tests;

/// <summary>Pure Android APK update logic (plan client-auto-update, task 13): src/IdNet.Client.Droid/ApkUpdate.cs is linked into this
/// project (Android-free by design) so the SHA-256 verification and install-session result mapping run on the host test runner (offer selection
/// from the selected source's manifest: ApkUpdateOffMeshTests). Hash helpers over in-memory bytes; the real-device install dialog flow stays on
/// the manual-checks list.</summary>
public class ApkUpdateFlowTests
{
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Android_Artifact_Contract_Matches_The_Deploy_Layout()
    {
        Assert.Equal("android", ApkUpdate.PlatformKey);                 // the manifest / announcement platform key the server publishes generically
        Assert.Equal("idnet-client-android.apk", ApkUpdate.ApkFileName);       // scripts/build.sh: artifacts/idnet-client-android.apk → <dl-dir>/<stamp>/idnet-client-android.apk
    }

    // ---- hash verification (bytes + the offer's expected hash → ok / mismatch) -------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sha256_Mismatch_Is_Detected_Across_Boundary_Sized_Inputs()
    {
        var big = new byte[100_000]; // larger than any internal block size — the hash covers the WHOLE stream, not a prefix
        Random.Shared.NextBytes(big);
        Assert.True(ApkUpdate.Sha256Matches(new MemoryStream(big), Sha(big)));

        big[^1] ^= 0xFF; // flip the LAST byte: only a full-stream hash notices
        Assert.False(ApkUpdate.Sha256Matches(new MemoryStream(big), Sha([.. big[..^1], (byte)(big[^1] ^ 0xFF)])));
    }

    // ---- install session results (assertable without a device; the system dialog itself stays manual-checks) ---------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(ApkUpdate.StatusPendingUserAction)] // the confirmation dialog is next — not a failure
    [InlineData(ApkUpdate.StatusSuccess)]
    [InlineData(ApkUpdate.StatusFailureAborted)]    // the user's own cancel — Install stays offered without a red error line
    public void Install_Status_That_Is_Not_A_Failure_Maps_To_No_Error(int status)
    {
        Assert.Null(ApkUpdate.DescribeInstallFailure(status, "ignored"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Conflict_Names_The_Signing_Key_And_Keeps_The_System_Message()
    {
        var text = ApkUpdate.DescribeInstallFailure(5, "INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match"); // STATUS_FAILURE_CONFLICT

        Assert.NotNull(text);
        Assert.Contains("signing key", text);
        Assert.Contains("uninstalling idnet deletes this device's profile", text); // #405: the way out costs the node key —
        Assert.Contains("needs a new join link", text);                            // say so before the user uninstalls
        Assert.EndsWith("INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match", text); // the system's own reason travels verbatim
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Unknown_Failure_Status_Still_Reports_Its_Code()
    {
        Assert.Equal("install failed (status 42)", ApkUpdate.DescribeInstallFailure(42, null));
        Assert.Equal("not enough storage", ApkUpdate.DescribeInstallFailure(6, "  ")); // a blank system message is dropped, not appended
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Result_Extras_Match_The_Android_Constants()
    {
        Assert.Equal("android.content.pm.extra.STATUS", ApkUpdate.ExtraStatus);                 // PackageInstaller.EXTRA_STATUS
        Assert.Equal("android.content.pm.extra.STATUS_MESSAGE", ApkUpdate.ExtraStatusMessage);  // PackageInstaller.EXTRA_STATUS_MESSAGE
        Assert.Equal("android.intent.extra.INTENT", ApkUpdate.ExtraIntent);                     // Intent.EXTRA_INTENT — the confirmation activity
    }
}
