using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Security;

namespace IdNet.Server;

/// <summary>Single owner of web-admin 2FA state (plan server-web-2fa-totp), consumed by the web layer's auth endpoints:
/// the TOTP secret lifecycle (setup → confirm → enabled → disable) persisted in security.json, the in-memory session
/// store that short-lived bearer sessions live in, and per-source login lockout. Like <c>ClientStore</c>/<c>ProxyService</c>:
/// one lock guards all mutable state, persistence is an atomic tmp+move rewrite — and because this file holds the TOTP
/// secret it is created 0600 on Unix and neither the secret nor any session token ever reaches a log line or an HTTP
/// response body outside <see cref="Setup"/>. Sessions and lockout counters are deliberately RAM-only: a restart forcing
/// every operator to re-login is a feature, not a bug. The clock is injectable so tests slide TTLs and windows without
/// sleeping; no API here mentions any HTTP type — the web layer maps results onto status codes.</summary>
public sealed class SecurityService : IDisposable
{
    /// <summary>Sliding session TTL: activity within this window extends expiry (plan risk "making session TTL configurable"
    /// is deferred, so it stays a constant).</summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(30);

    /// <summary>Hard cap on concurrent sessions — same order as <c>JoinLinkStore.MaxPending</c>; over cap the entry with the
    /// earliest expiry goes (the least-recently-active session), so a token-spam loop cannot grow RAM.</summary>
    public const int MaxSessions = 1000;

    /// <summary>A failed login is answered only after this delay (slows down guessing) — mirrors
    /// <c>Socks5Options.FailedAuthDelay</c>. The caller awaits <see cref="RecordFailureAsync"/> or delays itself; the
    /// delay must be uniform across wrong-token and wrong-code failures so neither response leaks which half missed.</summary>
    public static readonly TimeSpan FailedLoginDelay = TimeSpan.FromSeconds(1);

    /// <summary>This many failures from one source within <see cref="LockoutWindow"/> lock the source out — reuses
    /// <c>Socks5Options.LockoutFailures</c> unchanged.</summary>
    public const int LockoutFailures = 5;

    /// <summary>Counting window for <see cref="LockoutFailures"/> — reuses <c>Socks5Options.LockoutWindow</c> unchanged.</summary>
    public static readonly TimeSpan LockoutWindow = TimeSpan.FromSeconds(60);

    /// <summary>How long a locked source stays locked. Chosen as 60 s rather than Socks5's 5 min: with no backup codes an
    /// operator fat-fingering codes against their own admin UI should wait about a minute, not five, while the uniform
    /// per-failure delay keeps any online guessing impractical regardless (task 02 spec fixes this value).</summary>
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);

    private const string LogPrefix = "[security]";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    // Mutable stored row: the JSON (de)serializer needs plain setters. The secret is base32 text and null once disabled —
    // "erases the secret" means it leaves both RAM and the file, so Disable writes {"enabled": false} with no other field.
    private sealed class StoredFile
    {
        public bool Enabled { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SecretBase32 { get; set; }
    }

    private sealed record Session(DateTimeOffset ExpiresAtUtc, string RemoteIp);

    // Per-source login-failure bookkeeping, shaped like Socks5Server's SourceAuthState: a sliding queue of failure times
    // plus the lockout deadline a full window sets.
    private sealed class SourceState
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public DateTimeOffset LockedUntil { get; set; }
    }

    private readonly object _gate = new();
    private readonly string? _path;               // security.json location; null keeps everything in memory (tests)
    private readonly Func<DateTimeOffset> _now;   // injectable clock so tests slide TTLs/windows without sleeping
    private readonly Action<LogLevel, string>? _log;
    private readonly string _accountLabel;        // otpauth label shown in the authenticator app
    private readonly Timer _sweeper;              // 60 s sweep frees expired sessions and stale sources, like JoinLinkStore's

    private bool _enabled;
    private byte[]? _secret;         // the ACTIVE secret — only non-null (and only persisted) once confirmed
    private byte[]? _pendingSecret;  // minted by Setup, never persisted: restarting mid-setup simply discards it
    private readonly Dictionary<string, Session> _sessions = new(); // key: lowercase hex SHA-256 of the token — never the token itself
    private readonly Dictionary<string, SourceState> _sources = new();

    /// <param name="path">Where to persist (security.json); null keeps everything in memory (tests).</param>
    /// <param name="clock">Time source; defaults to UTC wall clock. Tests inject a controllable one to test sliding TTL,
    /// window expiry and lockout duration deterministically.</param>
    /// <param name="log">Optional sink following the server convention (<see cref="LogLevel"/> + message). It receives
    /// lifecycle notices and lockout warnings only — never the secret, a code or a session token.</param>
    /// <param name="accountLabel">Account part of the otpauth URI shown in authenticator apps ("idnet"-branded admin).</param>
    public SecurityService(string? path = null, Func<DateTimeOffset>? clock = null, Action<LogLevel, string>? log = null, string accountLabel = "admin")
    {
        _path = path;
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _accountLabel = accountLabel;
        lock (_gate)
        {
            LoadLocked();
        }

        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>True once setup has been confirmed: from then on the raw admin token alone no longer authorizes anything
    /// (the web layer's gate consults this per request).</summary>
    public bool Enabled
    {
        get { lock (_gate) { return _enabled; } }
    }

    /// <summary>A Setup was issued but not yet confirmed (or expired by restart). Lets the UI offer "confirm" again —
    /// the pending secret survives in RAM until enabled or re-minted.</summary>
    public bool HasPendingSetup
    {
        get { lock (_gate) { return !_enabled && _pendingSecret is not null; } }
    }

    /// <summary>Number of live sessions (expired ones included until swept) — for tests and a future status readout.</summary>
    public int ActiveSessions
    {
        get { lock (_gate) { return _sessions.Count; } }
    }

    // ---- TOTP lifecycle -----------------------------------------------------------------------

    /// <summary>Mints a fresh shared secret and returns its base32 text plus the otpauth:// provisioning URI (render as QR);
    /// 2FA is NOT enabled yet — only <see cref="Confirm"/> flips that, so showing this output costs nothing if the operator
    /// walks away. Re-minting replaces an earlier unconfirmed pending secret. Refuses while 2FA is on: enrolling a second
    /// factor over a live one must be disable-then-setup, never a silent swap.</summary>
    public (string SecretBase32, string OtpAuthUri) Setup()
    {
        lock (_gate)
        {
            if (_enabled)
            {
                throw new InvalidOperationException("two-factor authentication is already enabled — disable it before enrolling a new secret");
            }

            var secret = Totp.GenerateSecret();
            _pendingSecret = secret;
            return (Totp.Base32Encode(secret), Totp.GetOtpAuthUri(secret, _accountLabel));
        }
    }

    /// <summary>Validates <paramref name="code"/> once against the pending secret; on success promotes it to the active
    /// secret, flips enabled and persists — security.json appears with the secret at exactly this moment. A wrong code
    /// leaves everything unchanged so the operator can retry within their authenticator's window.</summary>
    public bool Confirm(string? code)
    {
        lock (_gate)
        {
            if (_enabled || _pendingSecret is null || !Totp.Verify(_pendingSecret, code, _now().ToUnixTimeSeconds()))
            {
                return false;
            }

            _secret = _pendingSecret;
            _pendingSecret = null;
            _enabled = true;
            PersistLocked();
            Log(LogLevel.Info, $"{LogPrefix} two-factor authentication enabled"); // lifecycle only — no secret material
            return true;
        }
    }

    /// <summary>Turns 2FA off: requires a currently-valid code (proving the operator still holds the device), then clears
    /// the flag, erases the secret from RAM and file, and drops every session — sessions exist because of 2FA, so none
    /// outlive it. Unknown/wrong codes change nothing.</summary>
    public bool Disable(string? code)
    {
        lock (_gate)
        {
            if (!_enabled || _secret is null || !Totp.Verify(_secret, code, _now().ToUnixTimeSeconds()))
            {
                return false;
            }

            _enabled = false;
            _secret = null;
            _pendingSecret = null;
            _sessions.Clear();
            PersistLocked();
            Log(LogLevel.Info, $"{LogPrefix} two-factor authentication disabled");
            return true;
        }
    }

    /// <summary>Validates <paramref name="code"/> once against the ACTIVE secret (post-<see cref="Confirm"/>) without
    /// touching any state — the second-factor seam the web login endpoint uses (plan server-web-2fa-totp task 03), so the
    /// secret itself never leaves this class. False while disabled (no active secret) or on any non-matching/malformed code.</summary>
    public bool VerifyCode(string? code)
    {
        lock (_gate)
        {
            return _enabled && _secret is not null && Totp.Verify(_secret, code, _now().ToUnixTimeSeconds());
        }
    }

    /// <summary>CLI recovery seam for <c>--web-totp-reset</c> (plan server-web-2fa-totp task 04): with host access but no
    /// authenticator, erase any stored TOTP state by rewriting security.json to the disabled form — the same atomic
    /// tmp+move a normal <see cref="Disable"/> persists, so the secret field leaves both RAM-bound formats identically.
    /// Runs before this class is even constructed; returns false when there was nothing to reset (no file), true when a
    /// file existed and now reads disabled-without-secret (even if it already was — re-running the flag stays idempotent).</summary>
    public static bool ResetTotpState(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        WriteStoredFile(path, new StoredFile { Enabled = false });
        return true;
    }

    // ---- sessions -----------------------------------------------------------------------------

    /// <summary>Mints a session after a successful login (the web layer has already checked token + code): 32 CSPRNG bytes
    /// base64url-encoded as the bearer token handed to the browser. Only its SHA-256 hash is kept — someone who later
    /// reads process memory or a heap dump cannot recover usable tokens any more than they could recover passwords from
    /// hashes. Sweeps first, then evicts earliest-expiry entries at cap so RAM stays bounded.</summary>
    public (string Token, DateTimeOffset ExpiresAt) CreateSession(string remoteIp)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (_gate)
        {
            var now = _now();
            SweepExpiredSessionsLocked(now);
            while (_sessions.Count >= MaxSessions)
            {
                string oldest = null!;
                var cutoff = DateTimeOffset.MaxValue;
                foreach (var (hash, s) in _sessions)
                {
                    if (s.ExpiresAtUtc < cutoff)
                    {
                        cutoff = s.ExpiresAtUtc;
                        oldest = hash;
                    }
                }

                _sessions.Remove(oldest); // least-recently-active session pays for the cap, never an attacker's fresh ones
            }

            var expiresAt = now + SessionTtl;
            _sessions[TokenHash(token)] = new Session(expiresAt, remoteIp);
            return (token, expiresAt);
        }
    }

    /// <summary>True iff the token names a live session — and slides its expiry to now+TTL on success, so an active
    /// operator is never logged out mid-task while 30 idle minutes are fatal. Expired entries are removed lazily here
    /// (plus opportunistically in <see cref="CreateSession"/> and on the 60 s timer). The dictionary keys hashes of
    /// 256-bit random tokens, so lookup timing leaks nothing worth attacking.</summary>
    public bool ValidateSession(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        lock (_gate)
        {
            var now = _now();
            SweepExpiredSessionsLocked(now);
            if (!_sessions.TryGetValue(TokenHash(token), out var session))
            {
                return false;
            }

            _sessions[TokenHash(token)] = session with { ExpiresAtUtc = now + SessionTtl };
            return true;
        }
    }

    /// <summary>Side-effect-free liveness (spec #278): sweeps expired entries and looks the token up, but never slides
    /// the TTL — an open SSE stream revalidates through this on every keepalive tick and must NOT immortalize its
    /// session; when it ends (disable, expiry, eviction) the stream has to close. Lookup timing: same hash keys as
    /// <see cref="ValidateSession"/>, so nothing leaks.</summary>
    public bool TryValidateSession(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        lock (_gate)
        {
            SweepExpiredSessionsLocked(_now());
            return _sessions.ContainsKey(TokenHash(token));
        }
    }

    // ---- per-source login lockout ---------------------------------------------------------------

    /// <summary>True while this source sits in its lockout period: the web layer must answer 401 without even comparing
    /// token or code, so a locked-out client cannot probe either half.</summary>
    public bool IsLockedOut(string remoteIp)
    {
        lock (_gate)
        {
            return _sources.TryGetValue(remoteIp, out var state) && state.LockedUntil > _now();
        }
    }

    /// <summary>Counts one failed login for this source (sliding window like Socks5Server.RecordFailure): past failures
    /// outside <see cref="LockoutWindow"/> are dropped before counting, and reaching <see cref="LockoutFailures"/> trips
    /// the lockout — clearing the queue so exactly one warn fires per lockout episode. Callers should apply
    /// <see cref="FailedLoginDelay"/> before responding (or use <see cref="RecordFailureAsync"/>).</summary>
    public void RecordFailure(string remoteIp)
    {
        lock (_gate)
        {
            PruneStaleSourcesLocked(_now());
            if (!_sources.TryGetValue(remoteIp, out var state))
            {
                state = new SourceState();
                _sources[remoteIp] = state;
            }

            var now = _now();
            if (state.LockedUntil > now)
            {
                return; // already locked: don't extend, don't double-warn
            }

            state.Failures.Enqueue(now);
            while (state.Failures.TryPeek(out var first) && now - first > LockoutWindow)
            {
                state.Failures.Dequeue();
            }

            if (state.Failures.Count >= LockoutFailures)
            {
                state.Failures.Clear();
                state.LockedUntil = now + LockoutDuration;
                Log(LogLevel.Warn, $"{LogPrefix} {remoteIp} locked out for {LockoutDuration.TotalSeconds:0} s after {LockoutFailures} failed logins");
            }
        }
    }

    /// <summary>Records the failure and waits out <see cref="FailedLoginDelay"/> — the uniform cost every rejected login
    /// pays so wrong-token and wrong-code responses are indistinguishable. Tests use the synchronous
    /// <see cref="RecordFailure"/> to stay delay-free under a fake clock.</summary>
    public async Task RecordFailureAsync(string remoteIp, CancellationToken ct = default)
    {
        RecordFailure(remoteIp);
        await Task.Delay(FailedLoginDelay, ct).ConfigureAwait(false);
    }

    /// <summary>A successful login wipes this source's failure history (reset-on-success): lockout punishes attack bursts,
    /// not an operator who returns later with valid credentials.</summary>
    public void RecordSuccess(string remoteIp)
    {
        lock (_gate)
        {
            _sources.Remove(remoteIp);
        }
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------------

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Drops expired sessions and sources with neither a live lockout nor a failure inside the window, keeping
    /// both tables bounded. Public so tests can force it; runs on the 60 s timer too.</summary>
    public void Sweep()
    {
        lock (_gate)
        {
            var now = _now();
            SweepExpiredSessionsLocked(now);
            PruneStaleSourcesLocked(now);
        }
    }

    private void SweepExpiredSessionsLocked(DateTimeOffset now)
    {
        List<string>? dead = null;
        foreach (var (hash, session) in _sessions)
        {
            if (now >= session.ExpiresAtUtc)
            {
                (dead ??= []).Add(hash);
            }
        }

        if (dead is not null)
        {
            foreach (var hash in dead)
            {
                _sessions.Remove(hash);
            }
        }
    }

    private void PruneStaleSourcesLocked(DateTimeOffset now)
    {
        List<string>? stale = null;
        foreach (var (ip, state) in _sources)
        {
            var recent = state.Failures.TryPeek(out _) && now - state.Failures.Last() <= LockoutWindow;
            if (state.LockedUntil <= now && !recent)
            {
                (stale ??= []).Add(ip);
            }
        }

        if (stale is not null)
        {
            foreach (var ip in stale)
            {
                _sources.Remove(ip);
            }
        }
    }

    // ---- persistence -----------------------------------------------------------------------------

    /// <summary>Reads security.json at construction: missing file = disabled (fresh install). Unreadable or corrupt JSON
    /// warns and starts disabled rather than killing the server — same fail-soft rule as ProxyService.Load. An enabled flag
    /// whose secret fails to decode is treated as disabled too (a gate with no code can never open).</summary>
    private void LoadLocked()
    {
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        StoredFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(_path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warn, $"{LogPrefix} security.json is unreadable ({ex.Message}) — starting with two-factor off");
            return;
        }

        if (file is null)
        {
            Log(LogLevel.Warn, $"{LogPrefix} security.json is empty — starting with two-factor off");
            return;
        }

        if (!file.Enabled)
        {
            return; // a stored-but-disabled secret would be dead weight anyway; RAM stays clean until the next Setup
        }

        if (!Totp.TryBase32Decode(file.SecretBase32, out var secret))
        {
            Log(LogLevel.Warn, $"{LogPrefix} security.json says enabled but has no decodable secret — starting with two-factor off");
            return;
        }

        _secret = secret;
        _enabled = true;
    }

    /// <summary>Serializes the current state and hands it to the shared atomic writer (<see cref="WriteStoredFile"/>).</summary>
    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        var file = new StoredFile { Enabled = _enabled, SecretBase32 = _enabled && _secret is not null ? Totp.Base32Encode(_secret) : null };
        WriteStoredFile(_path, file);
    }

    /// <summary>The shared secret writer (#211), shared with <see cref="ResetTotpState"/> so exactly one code path knows the on-disk
    /// schema: stale tmp deleted, the file BORN 0600 on Unix (a planted 0644 tmp cannot keep its mode — the old
    /// FileMode.Create+chmod-after order let it), published by an atomic tmp+move like the other stores. The serialized form never
    /// contains more than the flag and the base32 field — codes and session hashes are RAM-only.</summary>
    private static void WriteStoredFile(string path, StoredFile file) =>
        ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(file, Json) + "\n");

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);

    public void Dispose() => _sweeper.Dispose();
}
