using System.Text;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>The Ed25519 signature envelope over the downloads manifest (spec #210 task 01): the canonical payload — the wire document
/// minus <c>signature</c> — pinned byte-exact so signer and verifier can never drift on what was signed; the sign → verify round trip;
/// and the fail-closed half: any byte flip inside the signed content, any foreign key, and every malformed input answer false (or leave
/// the unsigned wire shape byte-identical for documents that carry no signature at all). Pure types over the real Core API — no disk, no HTTP.</summary>
public class UpdateSigningTests
{
    private static readonly byte[] Seed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(); // fixed 32-byte test seed — deterministic key pair
    private static string PubHex => UpdateSigning.PublicHex(Seed);

    private const string V2 = "2026.11.01.120000";

    private static DownloadArtifact Artifact(string platform, string file, char digest) =>
        new() { Platform = platform, File = file, Sha256 = new string(digest, 64), Size = 111 };

    /// <summary>The fixed two-release document the golden pins: latest + one retained older entry, two artifacts on the newest.</summary>
    private static DownloadsManifest Fixture() => new()
    {
        Latest = V2,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = V2,
                Artifacts = [Artifact("linux-x64", "idnet-client-linux-x64", 'a'), Artifact("android", "idnet-client-android.apk", 'b')],
            },
            new DownloadVersionEntry { Version = "2026.10.01.090000", Artifacts = [Artifact("linux-x64", "idnet-client-linux-x64", 'c')] },
        ],
    };

    // ---- the canonical payload (golden) -------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Canonical_Payload_Is_The_Wire_Document_Without_Signature_Pinned_Byte_Exact()
    {
        var golden = "{\"latest\":\"2026.11.01.120000\",\"versions\":["
            + "{\"version\":\"2026.11.01.120000\",\"artifacts\":["
            + "{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"" + new string('a', 64) + "\",\"size\":111},"
            + "{\"platform\":\"android\",\"file\":\"idnet-client-android.apk\",\"sha256\":\"" + new string('b', 64) + "\",\"size\":111}]},"
            + "{\"version\":\"2026.10.01.090000\",\"artifacts\":["
            + "{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"" + new string('c', 64) + "\",\"size\":111}]}]}";

        Assert.Equal(golden, Encoding.UTF8.GetString(UpdateSigning.CanonicalPayload(Fixture())));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Canonical_Payload_Ignores_The_Existing_Signature_Field()
    {
        var signed = UpdateSigning.Sign(Fixture(), Seed);
        Assert.NotNull(signed.Signature);
        Assert.Equal(Encoding.UTF8.GetString(UpdateSigning.CanonicalPayload(Fixture())), Encoding.UTF8.GetString(UpdateSigning.CanonicalPayload(signed)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Url_Carrying_Artifact_Emits_The_Absolute_Url_After_Size_And_Sign_Verifiably()
    {
        // Spec #378's additive wire field, golden-pinned: "url" rides AFTER "size" (record declaration order) and is
        // omitted when null — the fixture above (no Url) proves the pre-#378 bytes are untouched; this pins the new shape.
        const string url = "https://github.com/idchrono/id-network/releases/download/2026.11.01.120000/idnet-client-linux-x64";
        var manifest = new DownloadsManifest
        {
            Latest = V2,
            Versions = [new DownloadVersionEntry { Version = V2, Artifacts = [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = new string('a', 64), Size = 111, Url = url }] }],
        };

        var golden = "{\"latest\":\"2026.11.01.120000\",\"versions\":[{\"version\":\"2026.11.01.120000\",\"artifacts\":["
            + "{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"" + new string('a', 64) + "\",\"size\":111,\"url\":\"" + url + "\"}]}]}";
        Assert.Equal(golden, Encoding.UTF8.GetString(UpdateSigning.CanonicalPayload(manifest)));

        var signed = UpdateSigning.Sign(manifest, Seed); // the URL rides inside the signed content — a swapped URL fails like any other byte flip
        Assert.True(UpdateSigning.TryVerify(signed, PubHex));
        Assert.False(UpdateSigning.TryVerify(signed with { Versions = [manifest.Versions[0] with { Artifacts = [manifest.Versions[0].Artifacts[0] with { Url = url + "-evil" }] }] }, PubHex));
    }

    // ---- sign → verify ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Signed_Manifest_Verifies_Against_Its_Key_And_Round_Trips_Through_Json()
    {
        var signed = UpdateSigning.Sign(Fixture(), Seed);

        Assert.True(UpdateSigning.TryVerify(signed, PubHex));

        var reparsed = DownloadsManifest.Parse(signed.ToJson()); // the signature rides the wire shape: parse must hand it back intact
        Assert.Equal(signed.Signature, reparsed.Signature);
        Assert.True(UpdateSigning.TryVerify(reparsed, PubHex));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Signature_Is_Emitted_Last_And_Unsigned_Documents_Keep_The_Old_Wire_Shape()
    {
        var unsigned = Fixture();
        Assert.DoesNotContain("signature", unsigned.ToJson()); // WhenWritingNull: the pre-#210 byte shape is untouched for keyless publishers and old servers
        Assert.Equal(Encoding.UTF8.GetString(UpdateSigning.CanonicalPayload(unsigned)), unsigned.ToJson());

        var signed = UpdateSigning.Sign(unsigned, Seed);
        Assert.EndsWith("\"signature\":\"" + signed.Signature + "\"}", signed.ToJson());
    }

    public static IEnumerable<object[]> Tampered()
    {
        yield return new object[] { "latest", (Func<DownloadsManifest, DownloadsManifest>)(m => m with { Latest = "2026.11.01.120001" }) };
        yield return new object[] { "version", (Func<DownloadsManifest, DownloadsManifest>)(m => m with { Versions = m.Versions.Select((v, i) => i == 0 ? v with { Version = "2026.11.01.120002" } : v).ToList() }) };
        yield return new object[] { "artifact file", (Func<DownloadsManifest, DownloadsManifest>)(m => m with { Versions = m.Versions.Select((v, i) => i == 0 ? v with { Artifacts = v.Artifacts.Select((a, j) => j == 0 ? a with { File = "idnet-client-linux-arm64" } : a).ToList() } : v).ToList() }) };
        yield return new object[] { "artifact sha256", (Func<DownloadsManifest, DownloadsManifest>)(m => m with { Versions = m.Versions.Select((v, i) => i == 0 ? v with { Artifacts = v.Artifacts.Select((a, j) => j == 0 ? a with { Sha256 = new string('d', 64) } : a).ToList() } : v).ToList() }) };
        yield return new object[] { "artifact size", (Func<DownloadsManifest, DownloadsManifest>)(m => m with { Versions = m.Versions.Select((v, i) => i == 0 ? v with { Artifacts = v.Artifacts.Select((a, j) => j == 1 ? a with { Size = 222 } : a).ToList() } : v).ToList() }) };
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(Tampered))]
    public void Any_Byte_Flip_Inside_The_Signed_Content_Fails_Verification(string what, Func<DownloadsManifest, DownloadsManifest> tamper)
    {
        var signed = UpdateSigning.Sign(Fixture(), Seed);
        Assert.True(UpdateSigning.TryVerify(signed, PubHex)); // the control: the same object verifies before the flip

        Assert.False(UpdateSigning.TryVerify(tamper(signed), PubHex), what);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Byte_Flip_In_The_Serialized_Document_Fails_Verification_End_To_End()
    {
        var json = UpdateSigning.Sign(Fixture(), Seed).ToJson();
        var flipped = json.Replace("\"latest\":\"2026.11.01.120000\"", "\"latest\":\"2026.11.01.120001\""); // what an on-path attacker changes: bytes on the wire, not objects

        Assert.NotEqual(json, flipped);
        Assert.False(UpdateSigning.TryVerify(DownloadsManifest.Parse(flipped), PubHex));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Different_Key_And_A_Tampered_Signature_Field_Fail_Verification()
    {
        var signed = UpdateSigning.Sign(Fixture(), Seed);

        Assert.False(UpdateSigning.TryVerify(signed, UpdateSigning.PublicHex(Enumerable.Range(2, 32).Select(i => (byte)i).ToArray()))); // foreign key
        var flipped = (signed.Signature![0] == '0' ? '1' : '0') + signed.Signature[1..]; // one hex digit off — same length, decodes fine, must not verify
        Assert.False(UpdateSigning.TryVerify(signed with { Signature = flipped }, PubHex)); // the signature field itself tampered
        Assert.False(UpdateSigning.TryVerify(signed, null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryVerify_Fails_Closed_On_Malformed_Inputs_Never_Throws()
    {
        Assert.False(UpdateSigning.TryVerify(Fixture(), PubHex));                                            // unsigned document
        Assert.False(UpdateSigning.TryVerify(Fixture() with { Signature = "" }, PubHex));                    // empty
        Assert.False(UpdateSigning.TryVerify(Fixture() with { Signature = new string('z', 128) }, PubHex));  // not hex
        Assert.False(UpdateSigning.TryVerify(Fixture() with { Signature = new string('a', 127) }, PubHex));  // odd length
        Assert.False(UpdateSigning.TryVerify(Fixture() with { Signature = new string('a', 126) }, PubHex));  // right-ish length, wrong size (63 bytes)
        Assert.False(UpdateSigning.TryVerify(Fixture() with { Signature = new string('a', 128) }, PubHex));  // syntactically fine, not our signature
        Assert.False(UpdateSigning.TryVerify(Fixture(), "nope"));                                            // garbage key
        Assert.False(UpdateSigning.TryVerify(Fixture(), new string('a', 63)));                               // short key
        Assert.False(UpdateSigning.TryVerify(Fixture(), new string('a', 65)));                               // long key

        // #429: valid hex and 32 bytes long, but NOT a valid Ed25519 point — BouncyCastle 2.4.0 rejects these when it
        // builds the public-key parameters (ArgumentException "invalid public key"; ~half of all random 32-byte values
        // land here). The point construction used to sit OUTSIDE the try, so the throw escaped a method documented
        // never to throw — a correctly signed manifest under such a pin must still answer false.
        var signed = UpdateSigning.Sign(Fixture(), Seed);
        Assert.False(UpdateSigning.TryVerify(signed, new string('f', 64)));                                  // ff…ff — all-ones byte, not a point
        Assert.False(UpdateSigning.TryVerify(signed, new string('0', 64)));                                  // 00…00 — all-zero, not a point
        Assert.False(UpdateSigning.TryVerify(signed, "01" + new string('0', 62)));                           // 01 + 0…0, not a point
        Assert.False(UpdateSigning.TryVerify(signed, "02" + new string('0', 62)));                           // 02 + 0…0, not a point
    }
}
