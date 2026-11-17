namespace IdNet.Server.Tls;

/// <summary>State of the built-in Let's Encrypt subsystem (spec #233) as the <c>tls</c> SSE event and
/// <c>GET /api/tls</c> render it: <see cref="Disabled"/> when the operator turned it off (or it never started),
/// <see cref="Issuing"/> while an ACME order is in flight, <see cref="Issued"/> while a certificate serves (with
/// the CA name + expiry the card shows), and <see cref="Error"/> after a failed issuance/renewal — the message is
/// the CA/server sentence, the remediation the operator-facing repair hint. Records compare by value, so the
/// renewal loop re-signalling <see cref="Issued"/> after a hot-swap still fires <c>StateChanged</c> when the
/// expiry moved.</summary>
public abstract record TlsState
{
    /// <summary>TLS is off: no public host bound, no renewal running. Files under <c>&lt;data&gt;/tls/</c> may still exist.</summary>
    public sealed record Disabled : TlsState;

    /// <summary>An ACME HTTP-01 order for <paramref name="Domain"/> is in flight (or retrying after a transient error).</summary>
    public sealed record Issuing(string Domain) : TlsState;

    /// <summary>A certificate for <paramref name="Domain"/> serves on the public host: <paramref name="Issuer"/> is the
    /// issuer DN, <paramref name="NotAfter"/> when it expires (the renewal loop wakes before that).</summary>
    public sealed record Issued(string Domain, string Issuer, DateTimeOffset NotAfter) : TlsState;

    /// <summary>The last issuance/renewal attempt failed. <paramref name="Message"/> is what the CA said (or the bind /
    /// network error), <paramref name="Remediation"/> the fix to show the operator. The loop retries in the background.</summary>
    public sealed record Error(string Message, string Remediation) : TlsState;
}
