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
    private sealed record Pending(ClientConfig Cfg, string ClientId, DateTime ExpiresAtUtc);

    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new();
    // Why-dead ledger: token -> (reason, when it died) for links this store minted and then burned or expired. It is
    // what lets Status tell "expired" / "already used" / "replaced" apart from "unknown" (plan #81 item 2). RAM-only
    // like everything here, bounded, swept on the same 60 s timer: it holds NO config material — the token keys are
    // exactly as exposed as the pending table's already were, and never logged.
    private readonly Dictionary<string, (string Reason, DateTime DeadAtUtc)> _dead = new();
    private readonly TimeSpan _defaultTtl;
    private readonly Timer _sweeper; // 60 s sweep frees expired keys from RAM (Redeem/Create sweep opportunistically too)

    /// <summary>Rejects <see cref="Create"/> once this many links are pending — a leaked-link flood must not grow RAM.</summary>
    public const int MaxPending = 1000;

    /// <summary>Cap on the why-dead ledger — a dead-token flood (probing) must not grow RAM either; past the cap the
    /// oldest entries are evicted and their tokens degrade back to "unknown".</summary>
    public const int MaxDead = 4096;

    /// <summary>How long a dead link's reason is remembered before it degrades to "unknown" — far beyond any link's
    /// life (a 10-minute link nobody probed a day later is archaeology, not state).</summary>
    public static readonly TimeSpan DeadRetention = TimeSpan.FromHours(24);

    // Status reasons (the wire strings of GET /join/{token}/status, pinned by tests).
    public const string ReasonExpired = "expired";
    public const string ReasonUsed = "already used";
    public const string ReasonReplaced = "replaced"; // burned by an admin re-issue — never redeemed
    public const string ReasonUnknown = "unknown"; // never minted here (or forgotten) — no record, hence free to answer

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
            _pending[token] = new Pending(cfg, cfg.ClientId, expiresAtUtc);
            return (token, expiresAtUtc);
        }
    }

    /// <summary>Atomic single-use redemption: returns <c>(cfg, null)</c> exactly once per link. For an unknown,
    /// expired or already-used link returns <c>(null, error)</c>; <paramref name="clientIsUsable"/> is consulted
    /// (outside the lock) after the link is burned — a revoked client's link is consumed too (revocation is final,
    /// and the token must not stay probe-able). The caller maps the error onto its 404; the message is admin-facing.</summary>
    public (ClientConfig? Cfg, string? Error) Redeem(string token, Func<string, bool> clientIsUsable)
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
                RecordDeadLocked(token, ReasonExpired);
                return (null, "the join link has expired");
            }
            _pending.Remove(token); // burned: the usable check below decides the outcome
            RecordDeadLocked(token, ReasonUsed); // consumed either way — a revoked device's link was spent too
        }
        if (!clientIsUsable(p.ClientId))
        {
            return (null, "the device was revoked before its join link was used");
        }

        return (p.Cfg, null);
    }

    /// <summary>Non-consuming liveness probe: true while the link is pending and unexpired (viewing must never
    /// redeem — <see cref="Redeem"/> stays the only consuming path). The public join page uses <see cref="Status"/>
    /// instead, which additionally says <em>why</em> a dead link is dead.</summary>
    public bool IsLive(string token)
    {
        lock (_gate)
        {
            return _pending.TryGetValue(token, out var p) && DateTime.UtcNow < p.ExpiresAtUtc;
        }
    }

    /// <summary>Non-consuming why-dead probe (<see cref="IsLive"/> plus the reason): <c>(true, null)</c> while the link
    /// is pending and unexpired, otherwise <c>(false, reason)</c> with <see cref="ReasonExpired"/>,
    /// <see cref="ReasonUsed"/>, <see cref="ReasonReplaced"/> or <see cref="ReasonUnknown"/> (never minted here — the
    /// absence of a record IS the answer, so guessing stays as expensive as it was). Probing never burns anything.</summary>
    public (bool Live, string? Reason) Status(string token)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(token))
            {
                if (_pending.TryGetValue(token, out var p))
                {
                    if (DateTime.UtcNow < p.ExpiresAtUtc)
                    {
                        return (true, null);
                    }

                    _pending.Remove(token);
                    RecordDeadLocked(token, ReasonExpired); // the probe must not erase the honest answer
                    return (false, ReasonExpired);
                }

                if (_dead.TryGetValue(token, out var dead))
                {
                    return (false, dead.Reason);
                }
            }

            return (false, ReasonUnknown);
        }
    }

    /// <summary>Admin re-issue (plan #81 item 4): atomically burns every live pending link of <paramref name="clientId"/>
    /// (recorded <see cref="ReasonReplaced"/>) and mints a fresh token for the SAME stored config — the old link stops
    /// working the moment the new one exists. Expired pending entries of the client are swept to
    /// <see cref="ReasonExpired"/> on the way. Returns null when the client has no live pending link (expired / used /
    /// never issued here): the caller must then mint a fresh identity and hand it to <see cref="Create"/>.</summary>
    public (string Token, DateTime ExpiresAtUtc)? ReissueFor(string clientId, TimeSpan? ttl = null)
    {
        lock (_gate)
        {
            var live = BurnClientLocked(clientId);
            if (live.Count == 0)
            {
                return null;
            }

            // Same config for the same never-connected device — only the bearer token rotates.
            var cfg = live[0].Cfg;
            var expiresAtUtc = DateTime.UtcNow + (ttl ?? _defaultTtl);
            string token;
            do { token = NewToken(); } while (_pending.ContainsKey(token));
            _pending[token] = new Pending(cfg, clientId, expiresAtUtc);
            return (token, expiresAtUtc);
        }
    }

    /// <summary>Admin replacement (#197): burns every pending link of <paramref name="clientId"/> — a live one recorded
    /// <see cref="ReasonReplaced"/>, an already-expired one <see cref="ReasonExpired"/> — and mints a token for the NEW
    /// config the caller supplies, under one lock. Unlike <see cref="ReissueFor"/> the config is not reused: the
    /// device's identity was rotated, so a pending config built for the old identity is dead on arrival.
    /// Throws <see cref="InvalidOperationException"/> when the pending cap is reached (same wording as <see cref="Create"/>).</summary>
    public (string Token, DateTime ExpiresAtUtc) ReplaceFor(string clientId, ClientConfig cfg, TimeSpan? ttl = null)
    {
        var expiresAtUtc = DateTime.UtcNow + (ttl ?? _defaultTtl);
        lock (_gate)
        {
            BurnClientLocked(clientId);
            SweepLocked(); // free other clients' expired entries before the cap check
            if (_pending.Count >= MaxPending)
            {
                throw new InvalidOperationException($"too many pending join links ({MaxPending}) — wait for them to expire or be used, or revoke the devices");
            }

            string token;
            do { token = NewToken(); } while (_pending.ContainsKey(token));
            _pending[token] = new Pending(cfg, clientId, expiresAtUtc);
            return (token, expiresAtUtc);
        }
    }

    /// <summary>Removes every pending link of the client, recording why each died, and returns the ones that were still
    /// live (the caller's proof that the client had a usable link).</summary>
    private List<Pending> BurnClientLocked(string clientId)
    {
        var now = DateTime.UtcNow;
        var owned = _pending.Where(kvp => kvp.Value.ClientId == clientId).ToList();
        var live = owned.Where(kvp => now < kvp.Value.ExpiresAtUtc).Select(kvp => kvp.Value).ToList();
        foreach (var kvp in owned)
        {
            _pending.Remove(kvp.Key);
            RecordDeadLocked(kvp.Key, now >= kvp.Value.ExpiresAtUtc ? ReasonExpired : ReasonReplaced);
        }

        return live;
    }

    /// <summary>Drops expired pending entries (frees the keys from RAM, recording <see cref="ReasonExpired"/> in the
    /// why-dead ledger) and ages out ledger entries past <see cref="DeadRetention"/>. Runs on the 60 s timer and
    /// opportunistically in <see cref="Create"/>/<see cref="Redeem"/> — public so callers (and tests) can force it.</summary>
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
        var expired = _pending.Where(kvp => now >= kvp.Value.ExpiresAtUtc).ToList();
        foreach (var kvp in expired)
        {
            _pending.Remove(kvp.Key);
            RecordDeadLocked(kvp.Key, ReasonExpired); // the sweep must not erase the "expired" answer
        }

        var stale = _dead.Where(kvp => now - kvp.Value.DeadAtUtc > DeadRetention).Select(kvp => kvp.Key).ToList();
        foreach (var token in stale)
        {
            _dead.Remove(token);
        }
    }

    private void RecordDeadLocked(string token, string reason)
    {
        if (_dead.Count >= MaxDead && !_dead.ContainsKey(token))
        {
            var oldest = _dead.OrderBy(kvp => kvp.Value.DeadAtUtc).First().Key; // overflow: evict the stalest reason
            _dead.Remove(oldest);
        }

        _dead[token] = (reason, DateTime.UtcNow);
    }
}
