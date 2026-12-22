using System.Net.Http;
using System.Security.Cryptography;

namespace IdNet.Core.Updates;

/// <summary>How one streamed artifact download ended when it did not throw (spec #461: shared by the desktop client's
/// <c>UpdateService.DownloadAsync</c> and the server's own self-update): <see cref="Ok"/> = the bytes hash to the expected
/// SHA-256; <see cref="HttpError"/> = a non-success status (<see cref="VerifiedDownload.HttpStatus"/>);
/// <see cref="TooLarge"/> = the stream crossed the manifest-declared size plus <see cref="BoundedRead.ArtifactMarginBytes"/>
/// and the rest was not read; <see cref="HashMismatch"/> = the bytes hash to <see cref="VerifiedDownload.ActualSha256"/>.</summary>
public enum DownloadOutcome { Ok, HttpError, TooLarge, HashMismatch }

/// <summary>The result of <see cref="UpdateHttp.DownloadVerifiedAsync"/>: the outcome, the bytes received, the computed
/// hash (lowercase hex, set once the whole body was read) and the HTTP status of a non-success answer.</summary>
public sealed record VerifiedDownload(DownloadOutcome Outcome, long Bytes, string? ActualSha256 = null, int? HttpStatus = null);

/// <summary>The HTTP half of an update check and an update download, shared by the clients and the server (spec #461
/// moved it out of the client's <c>UpdateService</c>, behaviour unchanged): the bounded manifest GET (15 s, the
/// <see cref="BoundedRead.ManifestCapBytes"/> cap of spec #278, the #203/#376 root-cause wording) and the streamed,
/// incrementally hashed artifact download. The callers own their state machines and their messages; this class only
/// talks HTTP and never deletes the file it wrote — the caller's failure path does.</summary>
public static class UpdateHttp
{
    /// <summary>Budget for one manifest fetch: a small document over the public internet — short and explicit, a check
    /// fired from a timer must never linger on a dead origin.</summary>
    public static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Test seam (null in production): when set and it answers a reason for a URL, <see cref="FetchManifestAsync"/>
    /// answers null with that reason instead of touching the network. Since spec #461 every client checks the official feed
    /// from its first start, so the test suite's module initializer uses it to keep every app it builds off the real feed.</summary>
    internal static Func<string, string?>? FetchGuard { get; set; }

    /// <summary>The bounded http(s) GET of a manifest: any scheme other than http/https answers null; a non-success status
    /// answers null; a declared or streamed body over the cap throws <see cref="ManifestTooLargeException"/>; every other
    /// failure (TLS, DNS, connect, timeout) answers null and hands its root cause to <paramref name="onFailure"/>; only a
    /// genuine caller cancellation propagates. <paramref name="debug"/> receives the one-line failure diagnostic.
    /// <paramref name="handler"/> is a test seam (null = the default handler).</summary>
    public static async Task<string?> FetchManifestAsync(string url, CancellationToken ct, Action<string>? onFailure = null, Action<string>? debug = null, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        if (FetchGuard?.Invoke(url) is { } refused)
        {
            onFailure?.Invoke(refused); // the guard's reason stands in for a network failure — same silent contract
            return null;
        }

        try
        {
            using var client = handler is null ? new HttpClient { Timeout = ManifestTimeout } : new HttpClient(handler, disposeHandler: false) { Timeout = ManifestTimeout };
            var res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using (res)
            {
                if (!res.IsSuccessStatusCode)
                {
                    return null; // 404/5xx from whatever stands at that path: no manifest, stay silent
                }

                if (res.Content.Headers.ContentLength > BoundedRead.ManifestCapBytes)
                {
                    throw new ManifestTooLargeException(BoundedRead.ManifestCapBytes); // the header already admits it — do not read a single byte (spec #278)
                }

                // Spec #278: a chunk-wise bounded read, never ReadAsStringAsync — a body longer than the cap aborts at
                // the limit instead of being materialized, so the 15 s timeout is no longer the only bound.
                return await BoundedRead.ReadUtf8CappedAsync(
                    await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), BoundedRead.ManifestCapBytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not ManifestTooLargeException && !ct.IsCancellationRequested)
        {
            var reason = WhyFailed(e);
            debug?.Invoke($"update: GET {url} failed — {reason}"); // the cert rejection / handshake alert is the whole diagnostic story
            onFailure?.Invoke(reason); // spec #301: the check records this root cause as its `unreachable` detail
            return null; // TLS/DNS/connect failure — exactly the silent case the check's contract is built around
        }
    }

    /// <summary>Streams <paramref name="url"/> into a NEW file at <paramref name="path"/> while hashing it incrementally, and
    /// compares the result against <paramref name="expectedSha256"/> (trimmed, case ignored). A positive
    /// <paramref name="declaredSize"/> caps the stream at that size plus <see cref="BoundedRead.ArtifactMarginBytes"/>.
    /// <paramref name="budget"/> is the caller's wall-clock budget for connect + body: when it fires during the connect
    /// phase (and <paramref name="callerToken"/> did not) a <see cref="TimeoutException"/> names it; a later firing
    /// propagates as <see cref="OperationCanceledException"/> for the caller to name. Network and IO failures propagate.
    /// <paramref name="progress"/> receives the running byte count. The file is never deleted here.</summary>
    public static async Task<VerifiedDownload> DownloadVerifiedAsync(string url, string path, string expectedSha256, long declaredSize, TimeSpan timeout,
        CancellationToken callerToken, CancellationToken budget, Action<long>? progress = null, HttpMessageHandler? handler = null)
    {
        using var client = handler is null ? new HttpClient { Timeout = timeout } : new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
        HttpResponseMessage res;
        try
        {
            res = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && budget.IsCancellationRequested)
        { throw new TimeoutException($"downloading the update timed out after {(int)timeout.TotalMinutes} min from {url}"); }

        using (res)
        {
            if (!res.IsSuccessStatusCode)
            {
                return new VerifiedDownload(DownloadOutcome.HttpError, 0, HttpStatus: (int)res.StatusCode);
            }

            progress?.Invoke(0);
            using var sha256 = SHA256.Create();
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var stream = await res.Content.ReadAsStreamAsync(budget).ConfigureAwait(false);
            await using var body = stream;
            var buffer = new byte[81_920];
            int read; long total = 0;
            var artifactCap = declaredSize > 0 ? declaredSize + BoundedRead.ArtifactMarginBytes : (long?)null; // spec #278: the manifest's declared Size + a small margin bounds the stream; Size 0 (unknown) applies no cap
            while ((read = await body.ReadAsync(buffer.AsMemory(), budget).ConfigureAwait(false)) > 0)
            {
                sha256.TransformBlock(buffer, 0, read, null, 0); // hash incrementally — the artifact is verified as it lands, never after the fact
                await file.WriteAsync(buffer.AsMemory(0, read), budget).ConfigureAwait(false);
                total += read;
                progress?.Invoke(total);
                if (artifactCap is { } cap && total > cap)
                {
                    return new VerifiedDownload(DownloadOutcome.TooLarge, total);
                }
            }

            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var actual = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase)
                ? new VerifiedDownload(DownloadOutcome.Ok, total, actual)
                : new VerifiedDownload(DownloadOutcome.HashMismatch, total, actual);
        }
    }

    /// <summary>The actionable reason behind a failed HTTP attempt: .NET wraps the real cause in a generic outer message
    /// ("The SSL connection could not be established, see inner exception."), and the innermost message names what actually
    /// died (the rejected certificate, the TLS alert, DNS, the refused port). A blank root message renders as the type name.
    /// A timed-out attempt (#376) is named as the timeout instead of the bare "A task was canceled.".</summary>
    public static string WhyFailed(Exception e)
    {
        if (IsTimeout(e))
        {
            return $"the update source did not answer within {ManifestTimeout.TotalSeconds:0} s — the connection timed out";
        }

        var root = e.GetBaseException();
        return string.IsNullOrWhiteSpace(root.Message) ? root.GetType().Name : root.Message;
    }

    /// <summary>True when <paramref name="e"/> is an <see cref="HttpClient"/> request timeout (#376): the top of the chain is an
    /// <see cref="OperationCanceledException"/>, or a <see cref="TimeoutException"/> is nested in it. Callers filter a genuine
    /// caller cancellation before they get here, so a cancellation here IS the timeout.</summary>
    public static bool IsTimeout(Exception e)
    {
        if (e is OperationCanceledException) { return true; }
        for (var x = e.InnerException; x is not null; x = x.InnerException)
        {
            if (x is TimeoutException) { return true; }
        }

        return false;
    }
}
