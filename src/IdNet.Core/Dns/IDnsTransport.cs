namespace IdNet.Core.Dns;

/// <summary>One dial target of the forwarder's failover list (plan dns-forwarding #135): raw DNS query bytes in, raw
/// response bytes out, <c>null</c> = this transport failed (the forwarder fails over / SERVFAILs). The contract is
/// <see cref="DohClient"/>'s — DoH and plain DNS servers sit in the same list, behind the same breaker, cache and
/// single-flight join; <see cref="Stats"/> keeps the error-only snapshot shape the stats frame already carries.</summary>
public interface IDnsTransport : IDisposable
{
    /// <summary>Resolves one query. Null on failure (timeout, refused, unparseable); cancellation likewise yields
    /// null without recording a provider failure. Implementations retry internally and raise <see cref="DohStats"/>
    /// error state once per failed call, not once per attempt.</summary>
    Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct);

    /// <summary>The error-only snapshot (last error time/text + count) — same shape as <see cref="DohStats"/>.</summary>
    DohStats Stats { get; }
}
