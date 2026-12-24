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
/// store that short-lived bearer sessions live in, the TOTP replay guard and server-wide code budget (#314), and the
/// atomic per-source login lockout. Like <c>ClientStore</c>: one lock guards all mutable state, persistence is an
/// atomic tmp+move rewrite — and because this file holds the TOTP secret it is created 0600 on Unix and neither the
/// secret nor any session token ever reaches a log line or an HTTP response body outside <see cref="Setup"/>. Sessions,
/// lockout counters, the code budget and the last used TOTP step are deliberately RAM-only: a restart forcing every
/// operator to re-login is a feature, not a bug. The clock is injectable so tests slide TTLs and windows without
/// sleeping; no API here mentions any HTTP type — the web layer maps results onto status codes.</summary>
public sealed class SecurityService : IDisposable
{
    /// <summary>Sliding session TTL: activity within this window extends expiry (plan risk "making session TTL configurable"
    /// is deferred, so it stays a constant).</summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(30);

    /// <summary>Hard cap on concurrent sessions — same order as <c>JoinLinkStore.MaxPending</c>; over cap the entry with the
    /// earliest expiry goes (the least-recently-active session), so a token-spam loop cannot grow RAM.</summary>
    public const int MaxSessions = 1000;

    /// <summary>A failed login is answered only after this delay (slows down guessing). The caller awaits
    /// <see cref="EndLoginFailedAsync"/> or delays itself; the delay must be uniform across wrong-token and wrong-code
    /// failures so neither response leaks which half missed.</summary>
    public static readonly TimeSpan FailedLoginDelay = TimeSpan.FromSeconds(1);

    /// <summary>This many failures from one source within <see cref="LockoutWindow"/> lock the source out; failures in the
    /// window plus logins still in flight never exceed it, so concurrent requests cannot outrun the count.</summary>
    public const int LockoutFailures = 5;

    /// <summary>Counting window for <see cref="LockoutFailures"/>.</summary>
    public static readonly TimeSpan LockoutWindow = TimeSpan.FromSeconds(60);

    /// <summary>How long a locked source stays locked. Chosen as 60 s: with no backup codes an
    /// operator fat-fingering codes against their own admin UI should wait about a minute, not five, while the uniform
    /// per-failure delay keeps any online guessing impractical regardless (task 02 spec fixes this value).</summary>
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);

    /// <summary>Server-wide budget (#314): this many logins with the CORRECT admin token but a wrong (or replayed) code
    /// within <see cref="CodeFailureWindow"/> suspend every code check for <see cref="CodeSuspension"/>. Only a token
    /// holder can spend it, so anonymous floods never lock the operator out, while a leaked token guessing codes across
    /// many sources gets about 960 guesses a day and is named in the log.</summary>
    public const int CodeFailureBudget = 10;

    /// <summary>Sliding counting window for <see cref="CodeFailureBudget"/>.</summary>
    public static readonly TimeSpan CodeFailureWindow = TimeSpan.FromMinutes(15);

    /// <summary>How long code checks stay suspended (every login refused) once the budget is spent.</summary>
    public static readonly TimeSpan CodeSuspension = TimeSpan.FromMinutes(15);

    private const string LogPrefix = "[security]";

    // Stand-in key so a login while 2FA is off still runs the same TOTP scan (uniform timing); its result is ignored.
    private static readonly byte[] TimingOnlySecret = new byte[Totp.SecretLength];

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

    // Per-source login bookkeeping: a sliding queue of failure times, the lockout deadline a full window sets, and the
    // logins admitted but not yet finished (counted against the window so concurrent attempts cannot all get past it).
    private sealed class SourceState
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public DateTimeOffset LockedUntil { get; set; }
        public int InFlight { get; set; }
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
    private long _lastUsedStep = long.MinValue;                   // RFC 6238 §5.2: newest TOTP step a login used (reset by confirm and disable)
    private readonly Queue<DateTimeOffset> _codeFailures = new(); // correct-token, wrong-code logins inside the budget window
    private DateTimeOffset _codeSuspendedUntil;                   // every login refused until then once the budget is spent
    private long _sessionEpoch;                                   // bumped by Confirm and Disable: a login accepted before either mints no session after it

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

    /// <summary>Set when security.json exists but cannot be used (unreadable, corrupt JSON, empty, or enabled without
    /// a decodable secret). While set the gate is up, no code is accepted and login answers 503 — the fail-closed state
    /// that keeps the second factor up until an operator on the host fixes the file. Never contains file bytes or secret
    /// material (#439).</summary>
    public string? LoadError { get; private set; }

    /// <summary>The path security.json is read from, or null for an in-memory service. The web layer names this file in
    /// the 503 recovery message so the operator knows exactly what to fix.</summary>
    public string? FilePath => _path;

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
    /// leaves everything unchanged so the operator can retry within their authenticator's window. Enabling drops every
    /// session (#314): one minted on the token alone while 2FA was off must not outlive the gate going up. The confirm
    /// code's step is NOT recorded as used — the request already carries the admin token, so replaying the code gives an
    /// observer nothing, and the operator's sign-in right after enabling must not fail.</summary>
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
            _lastUsedStep = long.MinValue;
            _sessions.Clear();
            _sessionEpoch++; // a token-only login accepted before this instant can no longer mint its session
            PersistLocked();
            Log(LogLevel.Info, $"{LogPrefix} two-factor authentication enabled"); // lifecycle only — no secret material
            return true;
        }
    }

    /// <summary>Turns 2FA off: requires a currently-valid code (proving the operator still holds the device) from a step
    /// newer than any a login already used (a sniffed login code cannot be replayed here), then clears the flag, erases
    /// the secret from RAM and file, and drops every session — sessions exist because of 2FA, so none outlive it.
    /// Unknown/wrong/replayed codes change nothing. Outside the code budget: the caller already holds a live session.</summary>
    public bool Disable(string? code)
    {
        lock (_gate)
        {
            if (!_enabled || _secret is null
                || !Totp.TryVerify(_secret, code, _now().ToUnixTimeSeconds(), out var step) || step <= _lastUsedStep)
            {
                return false;
            }

            _enabled = false;
            _secret = null;
            _pendingSecret = null;
            _lastUsedStep = long.MinValue; // the used step belonged to the erased secret; the next confirm starts fresh
            _sessions.Clear();
            _sessionEpoch++;
            PersistLocked();
            Log(LogLevel.Info, $"{LogPrefix} two-factor authentication disabled");
            return true;
        }
    }

    /// <summary>The login verdict for the second factor (#314), given whether the caller's constant-time admin-token
    /// compare matched — the seam the web login endpoint uses, so the secret itself never leaves this class. The TOTP scan
    /// runs for uniform timing, except in the fail-closed load-error state (#439) where the verdict is refused before the
    /// scan. While 2FA is off the token alone decides. While the code budget is spent every login is refused. With the
    /// correct token, a wrong code or one from an already used step (RFC 6238 §5.2 replay guard) spends one unit of the
    /// server-wide budget and is refused; otherwise the step is recorded as used and the login accepted. A wrong token
    /// never touches the used step or the budget, so anonymous guessing can neither burn a live code nor lock the
    /// operator out.</summary>
    public bool TryAcceptLoginCode(string? code, bool tokenOk) => TryAcceptLoginCode(code, tokenOk, out _);

    /// <summary><see cref="TryAcceptLoginCode(string?, bool)"/> that also returns the session epoch the verdict was made
    /// under; the login endpoint hands it to <see cref="TryCreateSession"/> so a login accepted before a
    /// <see cref="Confirm"/> or <see cref="Disable"/> cannot mint its session after it.</summary>
    public bool TryAcceptLoginCode(string? code, bool tokenOk, out long epoch)
    {
        lock (_gate)
        {
            epoch = _sessionEpoch;
            if (LoadError is not null)
            {
                return false; // fail closed (#439): no code is accepted and neither the used step nor the budget is touched
            }

            var now = _now();
            bool codeOk = Totp.TryVerify(_secret ?? TimingOnlySecret, code, now.ToUnixTimeSeconds(), out var step);
            if (!_enabled || _secret is null)
            {
                return tokenOk;
            }

            if (_codeSuspendedUntil > now || !tokenOk)
            {
                return false;
            }

            if (!codeOk || step <= _lastUsedStep)
            {
                RecordCodeFailureLocked(now);
                return false;
            }

            _lastUsedStep = step;
            return true;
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
        lock (_gate)
        {
            return TryCreateSession(remoteIp, _sessionEpoch)!.Value; // the current epoch always matches under the lock
        }
    }

    /// <summary><see cref="CreateSession"/> for a login accepted under <paramref name="epoch"/> (from
    /// <see cref="TryAcceptLoginCode(string?, bool, out long)"/>): null, and nothing minted, when a <see cref="Confirm"/>
    /// or <see cref="Disable"/> ran in between (#314) — the caller then fails the login like any other.</summary>
    public (string Token, DateTimeOffset ExpiresAt)? TryCreateSession(string remoteIp, long epoch)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (_gate)
        {
            if (epoch != _sessionEpoch)
            {
                return null;
            }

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

    /// <summary>Atomic admission for one login attempt from <paramref name="source"/> (the web layer's source key): refused
    /// while the source sits in its lockout period, or while its failures inside <see cref="LockoutWindow"/> plus its
    /// attempts still in flight already reach <see cref="LockoutFailures"/> — so a burst of concurrent requests gets at
    /// most that many evaluated. A refused attempt must be answered without comparing token or code; every admitted one
    /// must be paired with exactly one <see cref="EndLogin"/> (or <see cref="EndLoginFailedAsync"/>).</summary>
    public bool TryBeginLogin(string source)
    {
        lock (_gate)
        {
            var now = _now();
            PruneStaleSourcesLocked(now);
            if (!_sources.TryGetValue(source, out var state))
            {
                state = new SourceState();
                _sources[source] = state;
            }

            if (state.LockedUntil > now)
            {
                return false;
            }

            DropExpiredFailures(state, now);
            if (state.Failures.Count + state.InFlight >= LockoutFailures)
            {
                return false;
            }

            state.InFlight++;
            return true;
        }
    }

    /// <summary>Finishes an attempt admitted by <see cref="TryBeginLogin"/>. A success wipes the source's history
    /// (reset-on-success: lockout punishes attack bursts, not an operator who returns with valid credentials) but keeps
    /// the entry while other attempts from the source are still in flight, so they stay counted. A failure
    /// joins the sliding window, and reaching <see cref="LockoutFailures"/> trips the lockout — clearing the queue so
    /// exactly one warn fires per lockout episode. Callers apply <see cref="FailedLoginDelay"/> before answering a failure
    /// (or use <see cref="EndLoginFailedAsync"/>).</summary>
    public void EndLogin(string source, bool success)
    {
        lock (_gate)
        {
            if (success)
            {
                if (_sources.TryGetValue(source, out var done))
                {
                    if (done.InFlight > 0)
                    {
                        done.InFlight--;
                    }

                    if (done.InFlight == 0)
                    {
                        _sources.Remove(source);
                    }
                    else
                    {
                        done.Failures.Clear(); // concurrent attempts keep their in-flight count; only the history goes
                        done.LockedUntil = default;
                    }
                }

                return;
            }

            var now = _now();
            if (!_sources.TryGetValue(source, out var state))
            {
                state = new SourceState(); // the entry is gone (defensive): this failure still counts
                _sources[source] = state;
            }

            if (state.InFlight > 0)
            {
                state.InFlight--;
            }

            if (state.LockedUntil > now)
            {
                return; // already locked: don't extend, don't double-warn
            }

            state.Failures.Enqueue(now);
            DropExpiredFailures(state, now);
            if (state.Failures.Count >= LockoutFailures)
            {
                state.Failures.Clear();
                state.LockedUntil = now + LockoutDuration;
                Log(LogLevel.Warn, $"{LogPrefix} {source} locked out for {LockoutDuration.TotalSeconds:0} s after {LockoutFailures} failed logins");
            }
        }
    }

    /// <summary>Ends the attempt as a failure, then waits out <see cref="FailedLoginDelay"/> — the uniform cost every
    /// rejected login pays so wrong-token and wrong-code responses are indistinguishable. Tests use the synchronous
    /// <see cref="EndLogin"/> to stay delay-free under a fake clock.</summary>
    public async Task EndLoginFailedAsync(string source, CancellationToken ct = default)
    {
        EndLogin(source, success: false);
        await Task.Delay(FailedLoginDelay, ct).ConfigureAwait(false);
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------------

    private static void DropExpiredFailures(SourceState state, DateTimeOffset now)
    {
        while (state.Failures.TryPeek(out var first) && now - first > LockoutWindow)
        {
            state.Failures.Dequeue();
        }
    }

    /// <summary>Spends one unit of the server-wide code budget; reaching <see cref="CodeFailureBudget"/> inside the window
    /// clears the queue, suspends code checks and logs exactly one warn naming the likely token leak — never a code.</summary>
    private void RecordCodeFailureLocked(DateTimeOffset now)
    {
        _codeFailures.Enqueue(now);
        while (_codeFailures.TryPeek(out var first) && now - first > CodeFailureWindow)
        {
            _codeFailures.Dequeue();
        }

        if (_codeFailures.Count >= CodeFailureBudget)
        {
            _codeFailures.Clear();
            _codeSuspendedUntil = now + CodeSuspension;
            Log(LogLevel.Warn, $"{LogPrefix} {CodeFailureBudget} logins with the correct admin token but a wrong code within {CodeFailureWindow.TotalMinutes:0} min"
                + $" — code checks suspended for {CodeSuspension.TotalMinutes:0} min; the admin token is likely compromised:"
                + " rotate it (<data>/web-token or IDNET_WEB_TOKEN) and restart");
        }
    }

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Drops expired sessions and sources with no live lockout, no failure inside the window and no attempt in
    /// flight, keeping both tables bounded. Public so tests can force it; runs on the 60 s timer too.</summary>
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
            if (state.LockedUntil <= now && !recent && state.InFlight == 0) // an attempt still in flight keeps its entry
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

    /// <summary>Reads security.json at construction: missing file = disabled (fresh install). A file that exists but
    /// cannot be used (unreadable, corrupt JSON, empty, or enabled without a decodable secret) fails closed (#439):
    /// the gate stays up, no code is accepted, and login answers 503 — the process and everything that does not depend
    /// on the admin UI keep running. Recovery is host access: fix or remove the file, then restart.</summary>
    private void LoadLocked()
    {
        if (_path is null || !File.Exists(_path))
        {
            return; // missing file = fresh install, two-factor off
        }

        string content;
        try
        {
            content = File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailClosed("unreadable: " + ex.Message);
            return;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            FailClosed("empty");
            return;
        }

        StoredFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StoredFile>(content, Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            FailClosed("not valid JSON");
            return;
        }

        if (file is null)
        {
            FailClosed("empty");
            return;
        }

        if (!file.Enabled)
        {
            return; // a stored-but-disabled secret would be dead weight anyway; RAM stays clean until the next Setup
        }

        if (!Totp.TryBase32Decode(file.SecretBase32, out var secret))
        {
            FailClosed("enabled without a decodable secret");
            return;
        }

        _secret = secret;
        _enabled = true;
    }

    /// <summary>Marks the service fail-closed (#439): the gate is up, no code can be accepted, and login answers 503.
    /// Logs one Error naming the failure class and the recovery — never file bytes or secret material.</summary>
    private void FailClosed(string errorClass)
    {
        _enabled = true;
        _secret = null;
        LoadError = errorClass;
        Log(LogLevel.Error, $"{LogPrefix} security.json is unreadable ({errorClass}) — web sign-in is refused until it is fixed: make it readable by the service user (mode 0600), or remove it / start once with --web-totp-reset (two-factor then starts off; re-enroll), then restart");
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
