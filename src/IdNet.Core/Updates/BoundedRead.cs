namespace IdNet.Core.Updates;

/// <summary>An update manifest response crossed <see cref="BoundedRead.ManifestCapBytes"/> — the read stopped at the
/// cap and nothing over it was ever materialized (spec #278). Dedicated type because the check flows route it
/// differently from every other fetch failure: a TLS/DNS/timeout failure stays the documented silence, while an
/// over-cap body is a hostile or grossly misconfigured source and surfaces as the invalid-manifest error.</summary>
public sealed class ManifestTooLargeException : Exception
{
    public int CapBytes { get; }

    public ManifestTooLargeException(int capBytes)
        : base($"the update manifest exceeded its {capBytes / 1024} KiB cap — the read was aborted at the limit and the body was never fully read")
    {
        CapBytes = capBytes;
    }
}

/// <summary>Spec #278: one bounded reader shared by the desktop (<c>IdNet.Client.Core</c>) and Android
/// (<c>IdNet.Client.Droid</c>) update checks. <c>ReadAsStringAsync</c> hands a stream of any length straight to a
/// string — an on-path server answering a multi-gigabyte body to the manifest URL would drive the root/privileged
/// updater toward OOM, bounded only by the 15 s timeout (a slow drip fits inside it). Reading chunk-wise and throwing
/// the moment the byte count crosses the cap makes the timeout irrelevant and the peak memory the cap itself.</summary>
public static class BoundedRead
{
    /// <summary>The manifest hard cap: real <c>manifest.json</c> documents are a few KiB (tens even with many retained
    /// releases); 2 MiB is orders of magnitude above any legitimate one while staying trivially small.</summary>
    public const int ManifestCapBytes = 2 * 1024 * 1024;

    /// <summary>Tolerance added to the signed manifest's <c>Size</c> when capping an artifact download: the hash check
    /// catches subtle mismatches anyway — this cap exists so a lying Content-Length/drip stream cannot grow the temp
    /// file without bound before the check ever runs.</summary>
    public const int ArtifactMarginBytes = 1024 * 1024;

    /// <summary>Reads <paramref name="body"/> chunk-wise into a UTF-8 string, aborting with
    /// <see cref="ManifestTooLargeException"/> the moment the byte count would exceed <paramref name="capBytes"/> —
    /// nothing over the cap is buffered, whatever was read is dropped with the exception.</summary>
    public static async Task<string> ReadUtf8CappedAsync(Stream body, int capBytes, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        var buf = new byte[81_920];
        while (true)
        {
            var n = await body.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break; // clean end below the cap — the whole body fits
            }

            if (ms.Length + n > capBytes)
            {
                throw new ManifestTooLargeException(capBytes);
            }

            ms.Write(buf, 0, n);
        }

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }
}
