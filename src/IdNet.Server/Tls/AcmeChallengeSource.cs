namespace IdNet.Server.Tls;

/// <summary>The one live HTTP-01 challenge (spec #233): while an order is in flight <see cref="TlsService"/> sets the
/// current token + key authorization and <see cref="PublicTlsHost"/> answers
/// <c>GET /.well-known/acme-challenge/{token}</c> with it; <see cref="Clear"/> retires it once the challenge is
/// resolved. One slot is enough — issuance is single-flight — and the token/key authorization are CA-visible values
/// anyway (the key authorization is public by design), so no secret handling applies here.</summary>
public sealed class AcmeChallengeSource
{
    private Slot? _current;

    public void Set(string token, string keyAuthorization)
    {
        Volatile.Write(ref _current, new Slot(token, keyAuthorization));
    }

    public void Clear()
    {
        Volatile.Write(ref _current, null);
    }

    /// <summary>The key authorization for exactly this <paramref name="token"/>, or false (the host answers 404 —
    /// unknown tokens, or none live).</summary>
    public bool TryGet(string token, out string keyAuthorization)
    {
        var slot = Volatile.Read(ref _current);
        if (slot is not null && string.Equals(slot.Token, token, StringComparison.Ordinal))
        {
            keyAuthorization = slot.KeyAuthorization;
            return true;
        }

        keyAuthorization = string.Empty;
        return false;
    }

    private sealed record Slot(string Token, string KeyAuthorization);
}
