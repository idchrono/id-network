using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using IdNet.Server.Logging;
using Microsoft.AspNetCore.Builder;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Extension;

namespace IdNet.Server.Tls;

/// <summary>Configuration for <see cref="TlsService"/> (spec #233). <see cref="DataDir"/> roots the TLS subtree
/// (<c>&lt;data&gt;/tls/</c>). <see cref="AcmeDirectoryUrl"/> is injectable — the production/staging constants are
/// <see cref="WellKnownServers.LetsEncryptV2"/> / <see cref="WellKnownServers.LetsEncryptStagingV2"/> and tests point it
/// at a mock directory. <see cref="Email"/> is the account contact (registration only tolerates null). The ports move
/// for tests (ephemeral 0). <see cref="HttpMessageHandlerFactory"/> injects the transport into Certes (the mock ACME
/// server is an in-process handler); null uses the real network. <see cref="InitialRetryBackoff"/> is the first
/// failure retry delay — minutes-scale by default to respect the LE rate limits, shortened only by tests.</summary>
public sealed record TlsServiceOptions
{
    public required string DataDir { get; init; }

    public required Uri AcmeDirectoryUrl { get; init; }

    public string? Email { get; init; }

    public int HttpsPort { get; init; } = 443;

    public int HttpPort { get; init; } = 80;

    public Func<string, HttpMessageHandler>? HttpMessageHandlerFactory { get; init; }

    public TimeSpan InitialRetryBackoff { get; init; } = TimeSpan.FromMinutes(1);

    public string TlsDir => Path.Combine(DataDir, "tls");
}

/// <summary>The built-in Let's Encrypt orchestrator (spec #233): <see cref="Start"/>/<see cref="Stop"/> bind/release the
/// public host, issuance runs ACME HTTP-01 through Certes (account key from <see cref="AcmeAccountStore"/>, fresh ECDSA
/// cert key, leaf + chain into <see cref="CertStore"/>), and a single background loop owns renewal: it re-orders when
/// the remaining lifetime drops below 1/3 of the total, preferring the CA's RFC 9773 ARI suggested window when the
/// directory offers <c>renewalInfo</c>. Every failure lands in <see cref="TlsState.Error"/> with a growing
/// minutes-scale backoff (never tighter than a minute — Let's Encrypt rate limits) plus a <see cref="ServerLog.Warn"/>
/// line carrying no key material, and never throws into the caller. The host is never restarted for a renewal — the
/// TLS selector re-reads <see cref="CertStore"/> per handshake (hot-swap).</summary>
public sealed class TlsService : IDisposable
{
    /// <summary>The repair hint shipped with every failure for now: the dominant causes are a blocked/occupied :80 and
    /// an unpublished DNS record. Task 04 maps specific CA/bind errors to per-case lines.</summary>
    internal const string DefaultRemediation =
        "make sure the domain resolves to this host and ports 80/443 are reachable from the public internet " +
        "(sudo ufw allow 80/tcp && sudo ufw allow 443/tcp), then retry";

    private readonly TlsServiceOptions _options;
    private readonly AcmeAccountStore _account;
    private readonly CertStore _certs;
    private readonly AcmeChallengeSource _challenges = new();
    private readonly PublicTlsHost _host;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string? _domain;
    private TimeSpan _retryBackoff;
    private volatile string? _contactEmail;

    public TlsService(TlsServiceOptions options)
    {
        _options = options;
        _account = new AcmeAccountStore(options.TlsDir);
        _certs = new CertStore(options.TlsDir);
        _certs.TryLoad(); // a stored fresh certificate must survive the restart without a new order
        _host = new PublicTlsHost(_certs, _challenges, options.HttpsPort, options.HttpPort);
    }

    /// <summary>The live state machine value — what <c>GET /api/tls</c> and the SSE <c>tls</c> event render.</summary>
    public TlsState State { get; private set; } = new TlsState.Disabled();

    /// <summary>Raised on every state transition (issuance progress, renewal expiry refresh, errors) — consumed by
    /// the SSE stream in task 04. Handlers run on the issuing loop / caller thread and must not block.</summary>
    public event Action<TlsState>? StateChanged;

    /// <summary>Resolved public http port while bound (the ACME challenge + redirect listener) — test seam and card
    /// diagnostics.</summary>
    public int? PublicHttpPort => _host.HttpPort;

    /// <summary>Resolved public https port while the TLS host is up, null until the first certificate.</summary>
    public int? PublicHttpsPort => _host.HttpsPort;

    /// <summary>When the loop plans to wake next (renewal or retry), null while stopped — test seam.</summary>
    internal DateTimeOffset? NextAttemptUtc { get; private set; }

    /// <summary>The shared certificate store (files + hot-swap signal) — the task 02 wiring hands the same store to
    /// the route table and the API.</summary>
    public CertStore Certificates => _certs;

    /// <summary>The route table the public https host serves when it binds (spec #233): Program wires
    /// <c>web.MapAdminRoutes</c> here at boot so <c>https://&lt;domain&gt;/</c> is the admin control plane with full
    /// parity — the same table the loopback and mesh listeners map. Assign before the first <see cref="Start"/>;
    /// a later value applies at the next host bind (stop → start).</summary>
    public Action<WebApplication>? ConfigureRoutes
    {
        get => _host.ConfigureRoutes;
        set => _host.ConfigureRoutes = value;
    }

    /// <summary>The ACME account contact the next account registration carries, overriding the construction-time
    /// <see cref="TlsServiceOptions.Email"/>: an operator who sets the mailbox in the TLS card on a server booted
    /// without one must still register the account WITH contact (Let's Encrypt expiration notices). Applied at the
    /// next issuance — a running renewal loop picks it up on its next order; <c>POST /api/tls/renew</c> (stop + start)
    /// applies it now. Null falls back to the construction value.</summary>
    internal string? ContactEmail
    {
        get => _contactEmail;
        set => _contactEmail = value;
    }

    /// <summary>Binds the public host and (re)starts the issuance/renewal loop for <paramref name="domain"/>. A stored
    /// certificate still valid for that domain goes straight to <see cref="TlsState.Issued"/> with no ACME order —
    /// only past the renewal threshold (or missing) does the loop order. Idempotent for the same domain; a different
    /// domain restarts the loop (the stored cert is replaced on issuance). Never throws: bind failures surface as
    /// <see cref="TlsState.Error"/>.</summary>
    public void Start(string domain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        var pending = StartCore(domain); // publishes state outside the lock, mesh-listener style — handlers may read the ports back
        if (pending is not null)
        {
            SetState(pending);
        }
    }

    /// <summary>Stops the loop and both public hosts (ports refuse new connections); the files under
    /// <c>&lt;data&gt;/tls/</c> stay for the next <see cref="Start"/>. Idempotent; state → Disabled.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            StopCore();
        }

        SetState(new TlsState.Disabled());
    }

    public void Dispose()
    {
        Stop();
    }

    /// <summary>Publishes a state transition — value-equal repeats are skipped (the renewal loop re-publishes
    /// <see cref="TlsState.Issued"/> after every cycle; only a moved expiry is news).</summary>
    private void SetState(TlsState state)
    {
        if (State.Equals(state))
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(state);
    }

    private TlsState? StartCore(string domain)
    {
        lock (_gate)
        {
            if (string.Equals(_domain, domain, StringComparison.OrdinalIgnoreCase) && _loop is { IsCompleted: false })
            {
                return null; // already serving this domain — idempotent
            }

            StopCore();
            _domain = domain;
            _retryBackoff = _options.InitialRetryBackoff;
            try
            {
                _host.Start(); // http always; https only when a certificate is already loaded
            }
            catch (Exception ex)
            {
                _domain = null;
                ServerLog.Warn($"[tls] cannot bind the public TLS host: {ex.Message}");
                return new TlsState.Error($"cannot bind the public TLS host: {ex.Message}", DefaultRemediation);
            }

            var fresh = FreshCertificateFor(domain, out var issuer, out var notAfter);
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunLoopAsync(_cts.Token));
            if (fresh)
            {
                _host.StartTls(); // stored cert → https answers immediately, no wait for an order
                ServerLog.Info($"[tls] serving stored certificate for {domain}: issuer {issuer}, valid until {notAfter:u}"); // startup names the expiry (spec #233)
                return new TlsState.Issued(domain, issuer!, notAfter!.Value);
            }

            return new TlsState.Issuing(domain);
        }
    }

    private void StopCore()
    {
        _cts?.Cancel();
        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try { loop.Wait(TimeSpan.FromSeconds(5)); } catch { /* the loop unwinds on cancel; never block the caller */ }
        }

        _cts?.Dispose();
        _cts = null;
        _challenges.Clear();
        _host.Stop();
        NextAttemptUtc = null;
        _domain = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var domain = _domain ?? "";
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var cert = _certs.Current;
                wait = cert is null || !MatchesDomain(cert, domain)
                    ? TimeSpan.Zero
                    : await PlanNextAsync(cert, ct); // renewal threshold / ARI window; zero when already due
                if (wait <= TimeSpan.Zero)
                {
                    // missing, foreign-domain, past the 1/3 threshold, or the ARI window closed — re-order now
                    SetState(new TlsState.Issuing(domain));
                    await IssueAsync(domain, ct);
                    ct.ThrowIfCancellationRequested(); // a Stop during the last network step must not resurrect the host below
                    _retryBackoff = _options.InitialRetryBackoff; // a good issuance resets the ladder
                    cert = _certs.Current!;
                    _host.StartTls(); // first certificate ever → bring https up around it (idempotent afterwards) — before announcing Issued, so a caller who sees the state can connect
                    SetState(new TlsState.Issued(domain, cert.Issuer, cert.NotAfter));
                    wait = await PlanNextAsync(cert, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) // never throw into the caller — this loop is the last line of the feature
            {
                ServerLog.Warn($"[tls] ACME work for {domain} failed: {ex.Message}");
                SetState(new TlsState.Error(Describe(ex), DefaultRemediation));
                wait = _retryBackoff;
                _retryBackoff = NextBackoff(_retryBackoff);
            }

            wait = wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1); // a CA misbehaving with expired windows cannot spin the loop
            NextAttemptUtc = DateTimeOffset.UtcNow + wait;
            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        NextAttemptUtc = null;
    }

    /// <summary>One full ACME HTTP-01 round-trip: account (mint-once key, register-or-reuse), order, the http-01
    /// challenge served live on the public :80, CSR with a fresh ECDSA key, and the chain into the store. Throws on
    /// any CA rejection — the caller turns it into the Error state.</summary>
    private async Task IssueAsync(string domain, CancellationToken ct)
    {
        var context = new AcmeContext(_options.AcmeDirectoryUrl, _account.LoadOrCreate(), HttpFor());
        await EnsureAccountAsync(context, _contactEmail ?? _options.Email); // the card-saved mailbox wins once set (see ContactEmail)
        var order = await context.NewOrder([domain]);
        ct.ThrowIfCancellationRequested();
        foreach (var authorization in await order.Authorizations())
        {
            var challenge = await authorization.Http()
                ?? throw new AcmeException($"the CA offered no HTTP-01 challenge for {domain}");
            ct.ThrowIfCancellationRequested();
            _challenges.Set(challenge.Token, challenge.KeyAuthz); // the CA fetches this from the public :80 host
            var result = await challenge.Validate();
            for (var poll = 0; result.Status is not (ChallengeStatus.Valid or ChallengeStatus.Invalid) && poll < 600; poll++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct); // real CAs validate asynchronously for seconds
                result = await challenge.Resource();
            }

            if (result.Status != ChallengeStatus.Valid)
            {
                throw new AcmeException(result.Error?.Detail is { } detail
                    ? $"the CA rejected the HTTP-01 challenge for {domain}: {detail}"
                    : $"the CA did not validate the HTTP-01 challenge for {domain}");
            }
        }

        _challenges.Clear();
        var certKey = KeyFactory.NewKey(KeyAlgorithm.ES256); // fresh key per issuance (LE-recommended)
        var chain = await order.Generate(new CsrInfo(), certKey);
        _certs.Save(chain.Certificate.ToPem(), [.. chain.Issuers.Select(i => i.ToPem())], certKey.ToPem());
        var issued = _certs.Current!;
        ServerLog.Info($"[tls] certificate issued for {domain}: issuer {issued.Issuer}, valid until {issued.NotAfter:u}"); // never the key material
    }

    /// <summary>Reuse the ACME account keyed by our minted key when the CA already knows it; register only then.
    /// <see cref="IAcmeContext.Account"/> asks with <c>onlyReturnExisting</c>, so a re-enable never mints a second
    /// account at the CA.</summary>
    private static async Task EnsureAccountAsync(IAcmeContext context, string? email)
    {
        try
        {
            await context.Account();
        }
        catch (AcmeRequestException)
        {
            if (email is { Length: > 0 } contact)
            {
                await context.NewAccount(contact, termsOfServiceAgreed: true);
            }
            else
            {
                await context.NewAccount((IList<string>)[], true);
            }
        }
    }

    /// <summary>When to wake for the next attempt: the CA's ARI suggested window when the directory offers
    /// <c>renewalInfo</c> and the certificate carries an AKI (a jittered instant inside it, per RFC 9773), else the
    /// plain threshold — renew once less than 1/3 of the total lifetime remains. Zero means due now.</summary>
    private async Task<TimeSpan> PlanNextAsync(X509Certificate2 cert, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var window = await TryGetRenewalWindowAsync(cert, ct);
        if (window is { } w)
        {
            if (w.End <= now)
            {
                return TimeSpan.Zero;
            }

            var start = w.Start > now ? w.Start : now;
            var span = (w.End > start ? w.End : start) - start;
            return (start - now) + TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * span.Ticks));
        }

        var threshold = cert.NotAfter - (cert.NotAfter - cert.NotBefore) / 3;
        return threshold > now ? threshold - now : TimeSpan.Zero;
    }

    private async Task<(DateTimeOffset Start, DateTimeOffset End)?> TryGetRenewalWindowAsync(X509Certificate2 cert, CancellationToken ct)
    {
        try
        {
            var certId = TryRenewalInfoCertId(cert);
            if (certId is null)
            {
                return null; // no AKI → the certificate is not ARI-addressable
            }

            var context = new AcmeContext(_options.AcmeDirectoryUrl, _account.LoadOrCreate(), HttpFor());
            var info = await context.GetRenewalInfo(certId);
            return (info.SuggestedWindow.Start, info.SuggestedWindow.End);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null; // no renewalInfo endpoint / CA error / malformed window → the plain threshold; ARI must never fail renewal
        }
    }

    /// <summary>ARI CertID per RFC 9773 §4.1 — base64url(AKI keyIdentifier) "." base64url(serial DER content), the
    /// exact shape Certes computes and <see cref="IAcmeContextExtensions.GetRenewalInfo"/> expects; null when the
    /// certificate has no authority key identifier (not ARI-addressable — e.g. our own test CA without one).</summary>
    private static string? TryRenewalInfoCertId(X509Certificate2 cert)
    {
        var bc = new X509CertificateParser().ReadCertificate(cert.RawData);
        var encoded = bc.GetExtensionValue(X509Extensions.AuthorityKeyIdentifier);
        if (encoded is null)
        {
            return null;
        }

        var keyId = AuthorityKeyIdentifier.GetInstance(X509ExtensionUtilities.FromExtensionValue(encoded)).KeyIdentifier?.GetOctets();
        if (keyId is not { Length: > 0 })
        {
            return null;
        }

        return $"{Base64Url(keyId)}.{Base64Url(bc.SerialNumber.ToByteArray())}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private AcmeHttpClient? HttpFor() =>
        _options.HttpMessageHandlerFactory is { } factory
            ? new AcmeHttpClient(_options.AcmeDirectoryUrl, new HttpClient(factory("acme")))
            : null;

    /// <summary>True when <paramref name="cert"/> was issued for exactly <paramref name="domain"/> (DNS SANs, case
    /// insensitive). The CN is not consulted — RFC 6125 says the SAN is authoritative.</summary>
    internal static bool MatchesDomain(X509Certificate2 cert, string domain)
    {
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        return san is not null &&
               san.EnumerateDnsNames().Any(name => string.Equals(name, domain, StringComparison.OrdinalIgnoreCase));
    }

    private bool FreshCertificateFor(string domain, out string? issuer, out DateTimeOffset? notAfter)
    {
        var cert = _certs.Current;
        if (cert is not null && cert.NotAfter > DateTimeOffset.UtcNow && MatchesDomain(cert, domain))
        {
            issuer = cert.Issuer;
            notAfter = cert.NotAfter;
            return true;
        }

        issuer = null;
        notAfter = null;
        return false;
    }

    /// <summary>The CA sentence when present, else the exception message — the Error state shows the operator what the
    /// CA said, never a stack trace.</summary>
    private static string Describe(Exception ex) =>
        ex is AcmeRequestException request && request.Error?.Detail is { } detail ? detail : ex.Message;

    /// <summary>The retry ladder: 1, 2, 4, 8 ... minutes, capped at a day — minutes-scale floor so a broken setup can
    /// never hammer the Let's Encrypt rate limits, growing so a persistent failure quiets down.</summary>
    internal static TimeSpan NextBackoff(TimeSpan current) =>
        TimeSpan.FromMinutes(Math.Min(current.TotalMinutes * 2, 60 * 24));
}
