using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdNet.Server.Tls;

/// <summary>The runtime-startable public listener for built-in TLS (spec #233), following the second-Kestrel-host
/// pattern of <c>WebServer.StartMeshListener</c> (ASP.NET Core forbids adding URLs to a started host, so
/// start/stop — not reconfiguration — is the supported lifecycle). One host pair, moved together:
/// <c>ListenAnyIP(httpPort)</c> answers ONLY <c>/.well-known/acme-challenge/{token}</c> from the live
/// <see cref="AcmeChallengeSource"/> and 301-redirects every other path to the same URL on https — and
/// <c>ListenAnyIP(httpsPort)</c> terminates TLS with a context built per handshake from <see cref="CertStore.Current"/>
/// + issuers, so a renewal hot-swaps the leaf with no restart and no dropped connections.
/// The https host only exists once a certificate is loaded (<see cref="Start"/> skips it otherwise,
/// <see cref="StartTls"/> adds it after the first issuance) — an open port that cannot complete a handshake is not
/// "serving TLS". Routes on the https host are the caller's (task 02 maps the full admin route table; with none it
/// answers 404). Ports are constructor parameters — production 443/80, tests ephemeral 0. <see cref="Stop"/> closes
/// both hosts and disposes them; a later start rebinds (stop-then-start rebinding, like the mesh listener).</summary>
public sealed class PublicTlsHost : IDisposable
{
    public const string ChallengePathPrefix = "/.well-known/acme-challenge/";

    // Throwaway in-memory self-sign used only to satisfy Kestrel's https startup check — OnAuthenticate always
    // overrides it with the real context (see StartHttpsCore). Never persisted, never served, never logged.
    private static readonly X509Certificate2 HandshakePlaceholder = CreateHandshakePlaceholder();

    private readonly object _gate = new();
    private readonly CertStore _certs;
    private readonly AcmeChallengeSource _challenges;
    private readonly int _httpsPort;
    private readonly int _httpPort;
    private WebApplication? _httpApp;
    private WebApplication? _httpsApp;
    private Action<WebApplication>? _configureRoutes;

    /// <summary>The route table the https host maps when it binds (spec #233): the caller wires the admin route here
    /// (Program: <c>web.MapAdminRoutes</c>) so <c>https://&lt;domain&gt;/</c> is the full control plane, not a 404 shell.
    /// Assign at boot — the value is read once, when the https host is (re)bound on start/stop; the http host never
    /// takes routes (it answers the ACME challenge and 301-redirects). Null → the https host answers 404, which is what
    /// the TLS-only handshake tests rely on. Volatile-backed: the writer is the boot thread, the reader a host-bind
    /// on another thread.</summary>
    public Action<WebApplication>? ConfigureRoutes
    {
        get => Volatile.Read(ref _configureRoutes);
        set => Volatile.Write(ref _configureRoutes, value);
    }

    private static X509Certificate2 CreateHandshakePlaceholder()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=idnet-tls-placeholder", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(3650));
    }

    public PublicTlsHost(
        CertStore certs,
        AcmeChallengeSource challenges,
        int httpsPort = 443,
        int httpPort = 80,
        Action<WebApplication>? configureRoutes = null)
    {
        _certs = certs;
        _challenges = challenges;
        _httpsPort = httpsPort;
        _httpPort = httpPort;
        ConfigureRoutes = configureRoutes;
    }

    /// <summary>Resolved http port while bound (port 0 → ephemeral, resolved on start), null while down.</summary>
    public int? HttpPort => Volatile.Read(ref _httpApp) is { } app ? ResolveBoundPort(app.Urls.FirstOrDefault(), _httpPort) : null;

    /// <summary>Resolved https port while the TLS host is up, null while down.</summary>
    public int? HttpsPort => Volatile.Read(ref _httpsApp) is { } app ? ResolveBoundPort(app.Urls.FirstOrDefault(), _httpsPort) : null;

    /// <summary>Binds the http host (always) and the https host when a certificate is already loaded. Throws on a bind
    /// failure (port taken / missing CAP_NET_BIND_SERVICE) — the caller surfaces it as a named card error.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_httpApp is null)
            {
                _httpApp = StartHttpCore();
            }

            StartTlsCore(); // no-op without a cert, idempotent with one
        }
    }

    /// <summary>Brings up the https host after the first issuance (idempotent; does not restart a running one — the
    /// selector picks up renewals on its own).</summary>
    public void StartTls()
    {
        lock (_gate)
        {
            StartTlsCore();
        }
    }

    /// <summary>Stops and disposes both hosts — afterwards the ports refuse new connections (files under
    /// <c>&lt;data&gt;/tls/</c> are untouched). Idempotent.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            DisposeCore(ref _httpsApp); // TLS first: stop answering https before http stops redirecting to it
            DisposeCore(ref _httpApp);
        }
    }

    public void Dispose() => Stop();

    private void StartTlsCore()
    {
        if (_httpsApp is not null || _certs.Current is null)
        {
            return; // already up, or nothing to serve yet
        }

        try
        {
            _httpsApp = StartHttpsCore();
        }
        catch
        {
            DisposeCore(ref _httpApp); // stop-then-start: a half-started public surface is worse than none (the mesh pattern)
            throw;
        }
    }

    private WebApplication StartHttpCore()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // same rule as the mesh host: no Kestrel noise on the CLI console
        builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(_httpPort));
        var app = builder.Build();
        app.Map(ChallengePathPrefix + "{token}", (string token) =>
            _challenges.TryGet(token, out var keyAuthorization)
                ? Results.Text(keyAuthorization, "text/plain")
                : Results.NotFound());
        app.MapFallback("/{*path}", context => // every other path: 301 to the same URL on https (port 443 is the default, so the stored Host port is dropped). The explicit {*path} pattern matters: the patternless MapFallback registers the SPA `{*path:nonfile}` constraint, which SILENTLY skips dotted paths like /downloads/manifest.json
        {
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location = $"https://{context.Request.Host.Host}{context.Request.Path}{context.Request.QueryString}";
            return Task.CompletedTask;
        });
        StartAndGuard(app);
        return app;
    }

    private WebApplication StartHttpsCore()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ConfigureHttpsDefaults(h =>
            {
                // A Kestrel https endpoint demands a certificate at startup (else dev-cert fallback), but a selector
                // is materialized as an SslStream CONSTRUCTOR callback — which SslStream then refuses to combine
                // with the ServerCertificateContext we need below ("'ServerCertificateSelectionCallback' option was
                // already set", handshake abort, probed). The placeholder only satisfies that startup check;
                // OnAuthenticate replaces it before any bytes flow, so it is never served.
                h.ServerCertificate = HandshakePlaceholder;
                h.OnAuthenticate = (_, sslOptions) => // per handshake → swapping CertStore.Current hot-swaps the served leaf with no restart
                {
                    var current = _certs.Current;
                    if (current is null)
                    {
                        throw new InvalidOperationException("the public TLS host has no certificate yet");
                    }

                    // Linux/OpenSSL presents ONLY the chain attached to the context (probed: with the bare leaf,
                    // `openssl verify` fails on the server side) — attach the issuers or browsers see an untrusted
                    // site. offline: a handshake must never block on OCSP/AIA fetches.
                    sslOptions.ServerCertificateContext = SslStreamCertificateContext.Create(current, [.. _certs.Issuers], offline: true);
                };
            });
            k.ListenAnyIP(_httpsPort, l => l.UseHttps());
        });
        var app = builder.Build();
        ConfigureRoutes?.Invoke(app); // the admin route table (Program wires web.MapAdminRoutes); unset → the host answers 404 (the handshake tests only need TLS)
        StartAndGuard(app);
        return app;
    }

    /// <summary>Starts the host (resolving an ephemeral port 0 into the real one) and disposes it if binding failed,
    /// so a failed bind never leaks a half-owned socket — the mesh-listener rule.</summary>
    private static void StartAndGuard(WebApplication app)
    {
        try
        {
            app.Start();
        }
        catch
        {
            DisposeCore(app);
            throw;
        }
    }

    private static void DisposeCore(ref WebApplication? app)
    {
        if (app is not null)
        {
            DisposeCore(app);
            app = null;
        }
    }

    private static void DisposeCore(WebApplication app)
    {
        try { app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { /* closing on the way down */ }
        try { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
    }

    private static int? ResolveBoundPort(string? url, int fallback) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : (fallback != 0 ? fallback : null);
}
