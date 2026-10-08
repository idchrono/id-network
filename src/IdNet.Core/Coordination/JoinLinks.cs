using System.Security.Cryptography;

namespace IdNet.Core.Coordination;

/// <summary>In-memory store of PENDING one-time join links (plan join-links). A join link is a bearer
/// credential — its token hands over the device's private key — so the store never persists anything and
/// keeps entries only for their (short) TTL: single-use with atomic redemption, expiry, a revocation check
/// at redeem time, and a cap on the number of pending links. Pending links do not survive a server restart
/// (a 10-minute link does not need persistence). Same lock conventions as <see cref="ClientStore"/>: one
/// lock, all state touched under it.</summary>
public sealed class JoinLinkStore
{
    private sealed record Pending(ClientConfig Cfg, string NetworkId, string ClientId, DateTime ExpiresAtUtc);

    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly TimeSpan _defaultTtl;
    private readonly Timer _sweeper; // 60 s sweep frees expired keys from RAM (Redeem/Create sweep opportunistically too)

    /// <summary>Rejects <see cref="Create"/> once this many links are pending — a leaked-link flood must not grow RAM.</summary>
    public const int MaxPending = 1000;

    /// <summary>Mints a link token: 128 bits of entropy, base64url without padding (22 chars, safe in a URL path).</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <param name="defaultTtl">Link lifetime when <see cref="Create"/> is called without an explicit TTL
    /// (default 10 min; tests inject a shorter one).</param>
    public JoinLinkStore(TimeSpan? defaultTtl = null)
    {
        _defaultTtl = defaultTtl ?? TimeSpan.FromMinutes(10);
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>Number of pending (not yet redeemed/expired) links.</summary>
    public int Count { get { lock (_gate) { return _pending.Count; } } }

    /// <summary>Records a fresh client config as a pending one-time link and returns its token + expiry.
    /// Throws <see cref="InvalidOperationException"/> when the pending cap is reached.</summary>
    public (string Token, DateTime ExpiresAtUtc) Create(ClientConfig cfg, TimeSpan? ttl = null)
    {
        var expiresAtUtc = DateTime.UtcNow + (ttl ?? _defaultTtl);
        lock (_gate)
        {
            SweepLocked(); // an expired-full table must not eat the cap
            if (_pending.Count >= MaxPending)
            {
                throw new InvalidOperationException($"too many pending join links ({MaxPending}) — wait for them to expire or be used, or revoke the devices");
            }

            string token;
            do { token = NewToken(); } while (_pending.ContainsKey(token)); // 128-bit space: at most a couple of collisions ever
            _pending[token] = new Pending(cfg, cfg.Network, cfg.ClientId, expiresAtUtc);
            return (token, expiresAtUtc);
        }
    }

    /// <summary>Atomic single-use redemption: returns <c>(cfg, null)</c> exactly once per link. For an unknown,
    /// expired or already-used link returns <c>(null, error)</c>; <paramref name="clientIsUsable"/> is consulted
    /// (outside the lock) after the link is burned — a revoked client's link is consumed too (revocation is final,
    /// and the token must not stay probe-able). The caller maps the error onto its 404; the message is admin-facing.</summary>
    public (ClientConfig? Cfg, string? Error) Redeem(string token, Func<string, string, bool> clientIsUsable)
    {
        Pending? p = null;
        lock (_gate)
        {
            if (string.IsNullOrEmpty(token) || !_pending.TryGetValue(token, out p))
            {
                return (null, "unknown join link");
            }

            if (DateTime.UtcNow >= p.ExpiresAtUtc)
            {
                _pending.Remove(token);
                return (null, "the join link has expired");
            }
            _pending.Remove(token); // burned: the usable check below decides the outcome
        }
        if (!clientIsUsable(p.NetworkId, p.ClientId))
        {
            return (null, "the device was revoked before its join link was used");
        }

        return (p.Cfg, null);
    }

    /// <summary>Non-consuming liveness probe: true while the link is pending and unexpired. The public join page
    /// uses it to 404 dead links (viewing must never redeem) — <see cref="Redeem"/> stays the only consuming path.</summary>
    public bool IsLive(string token)
    {
        lock (_gate)
        {
            return _pending.TryGetValue(token, out var p) && DateTime.UtcNow < p.ExpiresAtUtc;
        }
    }

    /// <summary>Drops expired entries (frees the keys from RAM). Runs on the 60 s timer and opportunistically
    /// in <see cref="Create"/>/<see cref="Redeem"/> — public so callers (and tests) can force it.</summary>
    public void Sweep()
    {
        lock (_gate)
        {
            SweepLocked();
        }
    }

    private void SweepLocked()
    {
        var now = DateTime.UtcNow;
        var expired = _pending.Where(kvp => now >= kvp.Value.ExpiresAtUtc).Select(kvp => kvp.Key).ToList();
        foreach (var token in expired)
        {
            _pending.Remove(token);
        }
    }
}
