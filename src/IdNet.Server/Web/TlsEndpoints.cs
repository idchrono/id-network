using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Core.Settings;
using IdNet.Server.Tls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/tls area (spec #233 task 02): the config surface of the built-in Let's Encrypt service.
/// <c>GET /api/tls</c> renders the live state for the TLS card (plus the downloads block the card needs for its
/// update-source follow warning), <c>PUT /api/tls</c> is the card's save (persist to settings.json, then start/stop the
/// service — files under <c>&lt;data&gt;/tls/</c> survive a disable), <c>POST /api/tls/renew</c> wakes the issuance/renewal
/// loop now instead of on its plan, and <see cref="StatePayload"/> is what the SSE <c>tls</c> event carries on every
/// transition. Conventions follow <c>ProxyEndpoints</c> / <c>DownloadsEndpoints</c>: <see cref="ApiResults"/> shapes, 401
/// from the bearer check (the routes sit behind the central session gate like every other /api area), 503 when the
/// service is not wired (test-only — the shipped server wires it whenever the web ui is up).
/// <remarks>A domain pinned with <c>--tls-domain</c> / <c>IDNET_TLS_DOMAIN</c> (see <c>TlsArg</c> in Program.cs) is
/// deploy-time configuration: GET reports <c>pinnedByFlag:true</c> with the pinned values and PUT answers 400 — the flag
/// wins, so the card renders read-only. Renew is still allowed: it acts on the running service, not on its config.</remarks>
internal static class TlsEndpoints
{
    /// <summary>The repair hint shipped instead of the generic one when a failure names a port bind. The dominant cause is
    /// the unprivileged <c>idnet</c> service user binding :443/:80 without <c>CAP_NET_BIND_SERVICE</c> — a unit installed
    /// before spec #233 does not carry it, so the fix is an explicit re-install (the same sentence is shown for a busy
    /// port, where the operator has to free :80 anyway). Spec AC: an error state must name the repair, never just fail.</summary>
    internal const string BindDeniedRemediation =
        "the server could not bind the public :443/:80 that https and the ACME challenge need — re-run " +
        "`idnet-server install-service` so the service unit grants CAP_NET_BIND_SERVICE (a unit installed before this " +
        "version does not carry it), or free the ports (a proxy already holding :80 must go); " +
        "the admin ui on loopback keeps serving either way — press retry once fixed";

    /// <summary>How the card is told to render the domain input: the exact shape the service can order a certificate
    /// for, shared by the CLI parse and the API so the two can never disagree.</summary>
    internal const string DomainHint =
        "a hostname like vpn.example.com — no scheme, port, path or IP address (unicode hostnames are accepted and stored as punycode)";

    /// <summary>The contact-address shape <see cref="IsContactEmail"/> accepts, as an example (the CA owns the mailbox check).</summary>
    internal const string EmailHint = "a contact address like ops@example.com";

    // PUT body: partial like the proxy's — nulls keep the current values, so the card can save just the toggle.
    private sealed record TlsConfigBody(bool? Enabled, string? Domain, string? Email);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/tls", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Tls is null)
            {
                return ApiResults.Err(ctx, "the built-in TLS is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, View(o));
        });

        app.MapPut("/api/tls", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Tls is null || o.Settings is null)
            {
                return ApiResults.Err(ctx, "the built-in TLS is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            TlsConfigBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<TlsConfigBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // a mistyped field or a missing Content-Type is the caller's error → the 400 below, not a 500
            if (body is null)
            {
                return ApiResults.Err(ctx, "a JSON body with the TLS settings is required", StatusCodes.Status400BadRequest);
            }

            if (o.TlsPinned is { } pin)
            {
                return ApiResults.Err(ctx,
                    $"the built-in TLS is pinned by {TlsArg.DomainFlag} / {TlsArg.DomainEnvVar} (domain {pin.Domain}) — it is read-only while pinned; drop the pin to manage TLS here",
                    StatusCodes.Status400BadRequest);
            }

            // Merge with what is stored, validate the MERGED result, and only then write anything: a rejected save must
            // leave both settings.json and the running service untouched (the card keeps its state and can be corrected).
            var settings = o.Settings;
            var currentDomain = settings.Get<string?>(SettingsStore.TlsDomainKey, null);
            var currentEmail = settings.Get<string?>(SettingsStore.TlsEmailKey, null);
            // Normalized on the way IN: the value stored, the value the order carries and the value the card reads back are
            // then the same string (an operator typing HTTPS://VPN.Example.COM/ gets vpn.example.com everywhere, not in one
            // place only — the state, settings.json and the ACME identifier must never disagree).
            var domain = body.Domain is null ? currentDomain : TryNormalizeDomain(body.Domain) ?? "";
            var email = body.Email is null ? currentEmail : body.Email.Trim();
            var enabled = body.Enabled ?? settings.Get(SettingsStore.TlsEnabledKey, false);

            if (body.Domain is { Length: > 0 } && TryNormalizeDomain(body.Domain) is null)
            {
                return ApiResults.Err(ctx, $"domain must be {DomainHint}, got \"{body.Domain}\"", StatusCodes.Status400BadRequest);
            }

            if (body.Email is { Length: > 0 } && !IsContactEmail(body.Email))
            {
                return ApiResults.Err(ctx, $"email must be {EmailHint}, got \"{body.Email}\"", StatusCodes.Status400BadRequest);
            }

            if (enabled && string.IsNullOrEmpty(domain))
            {
                return ApiResults.Err(ctx, $"domain is required to enable TLS — it must be {DomainHint}", StatusCodes.Status400BadRequest);
            }

            if (enabled && !IsContactEmail(email))
            {
                return ApiResults.Err(ctx, $"email is required to enable TLS — Let's Encrypt uses it as the account contact ({EmailHint})", StatusCodes.Status400BadRequest);
            }

            // The mailbox the NEXT account registration carries — a server booted before the operator typed an email
            // still registers WITH contact (Let's Encrypt expiration notices), not only after a restart (spec #233).
            o.Tls.ContactEmail = IsContactEmail(email) ? email : null;

            settings.Set(SettingsStore.TlsEnabledKey, enabled);
            if (body.Domain is not null)
            {
                settings.Set(SettingsStore.TlsDomainKey, string.IsNullOrEmpty(domain) ? null : domain);
            }

            if (body.Email is not null)
            {
                settings.Set(SettingsStore.TlsEmailKey, string.IsNullOrEmpty(email) ? null : email);
            }

            // Start is idempotent for the same domain and restarts the loop for a different one (a domain change re-orders);
            // Stop releases :443/:80 and leaves <data>/tls/ alone, so re-enabling a still-valid certificate binds again
            // without a new order (spec AC: disable → connection refused, files stay).
            if (enabled)
            {
                o.Tls.Start(domain!);
            }
            else
            {
                o.Tls.Stop();
            }

            return ApiResults.Ok(ctx, View(o));
        });

        app.MapPost("/api/tls/renew", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Tls is null)
            {
                return ApiResults.Err(ctx, "the built-in TLS is not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            if (o.Tls.State is TlsState.Disabled)
            {
                return ApiResults.Err(ctx, "the built-in TLS is off — enable it first (the TLS card, or " +
                    $"{TlsArg.DomainFlag} DOMAIN {TlsArg.EmailFlag} EMAIL)", StatusCodes.Status409Conflict);
            }

            var domain = DomainOf(o);
            if (string.IsNullOrEmpty(domain))
            {
                return ApiResults.Err(ctx, "the built-in TLS has no domain to renew — save one in the TLS card first", StatusCodes.Status409Conflict);
            }

            // Restart the loop NOW instead of on its plan: an issuance that errored (a rejected order, :80 unreachable, the
            // CA rate-limited) retried its backoff ladder and the operator who fixed the cause wants the next attempt this
            // second; a stored certificate past its renewal threshold (or absent) goes straight to a fresh order. A
            // certificate still comfortably fresh goes back to Issued without a needless order — the CA rate limits stay
            // intact, which is what "renew" must mean for a working certificate.
            o.Tls.Stop();
            o.Tls.Start(domain);
            return ApiResults.Ok(ctx, View(o));
        });
    }

    // ---- the wire shape (GET card + SSE payload) -------------------------------------------------------------

    /// <summary>The GET /api/tls body. <c>enabled</c> answers "is the built-in https host on" (a pin is always on; a
    /// service that failed its bind is ON with an error, so the card can show the repair hint instead of looking off);
    /// <c>domain</c>/<c>email</c> are the values the card edits — the pinned ones when pinned, else settings.json, so a
    /// disable keeps the form filled. The email is not a secret (it is registered with the CA) and the card prefills it,
    /// exactly like /api/proxy echoes its username; the ACME keys never appear anywhere on this surface.
    /// <c>state</c>/<c>issuer</c>/<c>notAfter</c>/<c>error</c>/<c>remediation</c> mirror <see cref="StatePayload"/>.</summary>
    private sealed record TlsView(
        bool Enabled,
        string Domain,
        string? Email,
        bool PinnedByFlag,
        string State,
        string? Issuer,
        DateTimeOffset? NotAfter,
        string? Error,
        string? Remediation,
        DownloadsBlockView Downloads);

    /// <summary>The downloads half of the card (spec #233 AC: saving a new domain warns that the clients' update source
    /// changes, disabling TLS warns that the stored one goes away). Read-only here — <c>PUT /api/downloads/source</c>
    /// owns it, and a <c>--public-downloads-url</c> pin is never modified by this area.</summary>
    private sealed record DownloadsBlockView(bool Enabled, bool Pinned, string? EffectiveBaseUrl);

    /// <summary>The SSE <c>tls</c> payload — one state's half of the card, sent on every
    /// <see cref="TlsService.StateChanged"/> so the UI paints the transition (issuing → issued / error) without a refetch.</summary>
    internal static object StatePayload(TlsState state) => state switch
    {
        TlsState.Issued issued => new { state = StateName(state), domain = issued.Domain, issuer = issued.Issuer, notAfter = issued.NotAfter },
        TlsState.Issuing issuing => new { state = StateName(state), domain = issuing.Domain },
        TlsState.Error error => new { state = StateName(state), error = error.Message, remediation = Remediation(error) },
        _ => new { state = StateName(state) },
    };

    /// <summary>The state token the card switches on: <c>disabled</c> (no public host, no renewal), <c>issuing</c> (an
    /// order in flight or retrying), <c>issued</c> (a certificate serves), <c>error</c> (the last attempt failed and the
    /// loop is retrying with backoff).</summary>
    internal static string StateName(TlsState state) => state switch
    {
        TlsState.Issued => "issued",
        TlsState.Issuing => "issuing",
        TlsState.Error => "error",
        _ => "disabled",
    };

    private static object View(WebOptions o)
    {
        var state = o.Tls!.State;
        var source = o.DownloadsSource;
        return new TlsView(
            Enabled: o.TlsPinned is not null || state is not TlsState.Disabled,
            Domain: DomainOf(o),
            Email: EmailOf(o),
            PinnedByFlag: o.TlsPinned is not null,
            State: StateName(state),
            Issuer: (state as TlsState.Issued)?.Issuer,
            NotAfter: (state as TlsState.Issued)?.NotAfter,
            Error: (state as TlsState.Error)?.Message,
            Remediation: state as TlsState.Error is { } error ? Remediation(error) : null,
            Downloads: new DownloadsBlockView(o.DownloadsEnabled, source?.Pinned ?? false, source?.EffectiveBaseUrl));
    }

    /// <summary>The domain to render / to restart the loop with: the pinned value first (it IS the effective config and
    /// the card shows it read-only even while a bind failed), then the running state's, then what settings.json stored —
    /// a stopped service still reports the domain it would serve, so the card keeps its input after a disable.</summary>
    private static string DomainOf(WebOptions o) =>
        o.TlsPinned?.Domain
        ?? o.Tls!.State switch
        {
            TlsState.Issuing issuing => issuing.Domain,
            TlsState.Issued issued => issued.Domain,
            _ => null,
        }
        ?? o.Settings?.Get<string?>(SettingsStore.TlsDomainKey, null)
        ?? "";

    private static string? EmailOf(WebOptions o) =>
        o.TlsPinned?.Email ?? o.Settings?.Get<string?>(SettingsStore.TlsEmailKey, null);

    // ---- validation + remediation mapping (shared with the CLI parse in Program.cs) -----------------------------

    /// <summary>The hostname validator behind both <c>PUT /api/tls</c> and the <c>--tls-domain</c> parse: a bare DNS
    /// hostname — no scheme, port, path, query, credentials, wildcard or IP literal — of at least two labels, every label
    /// a valid IDN in its punycode (STD-3) form. Returns the normalized ASCII host (lower-cased; a trailing dot dropped; a
    /// unicode host converted to the <c>xn--</c> ACE form the ACME order and the certificate SAN must carry), null for
    /// anything else. A single label is refused on purpose: Let's Encrypt cannot validate one, so an operator typing
    /// <c>intranet</c> or <c>192.168.1.5</c> gets this message now instead of a CA error a minute later.</summary>
    internal static string? TryNormalizeDomain(string? raw)
    {
        var value = raw?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(value) || value.Length > 253
            || value.Contains('*') || value.IndexOfAny([':', '/', '\\', '?', '#', '@', '%', ' ', '\t', ';', ',', '\'']) >= 0)
        {
            return null; // the classic paste-in of a whole URL / an email / a wildcard: the message names the shape it wants
        }

        var labels = value.Split('.');
        if (labels.Length < 2)
        {
            return null;
        }

        var ace = new string[labels.Length];
        // STD-3 rules: the label shape DNS and the CA accept (no underscore, no leading/trailing hyphen, no forbidden code point).
        var idnMap = HasUnicode(value) ? new IdnMapping { UseStd3AsciiRules = true } : null;
        for (var i = 0; i < labels.Length; i++)
        {
            var label = labels[i];
            if (label.Length is 0 or > 63)
            {
                return null;
            }

            if (idnMap is not null && label.Any(c => c > 127))
            {
                try
                {
                    label = idnMap.GetAscii(label); // throws for an illegal code point or label shape (STD-3: no underscore, no leading hyphen, …)
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException) // a globalization-invariant build without IDN data refuses rather than guessing
                {
                    return null;
                }
            }

            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
                || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                return null;
            }

            ace[i] = label;
        }

        var host = string.Join('.', ace).ToLowerInvariant();
        return IsIpLiteral(host) ? null : host;
    }

    /// <summary>The contact-address check the ACME account registration needs (the CA refuses an unparsable contact with an
    /// opaque urn, so the readable message belongs to us): one <c>@</c>, a non-empty local part, no whitespace, and a
    /// hostname after the <c>@</c> per <see cref="TryNormalizeDomain"/>. The mailbox itself is the CA's to prove.</summary>
    internal static bool IsContactEmail(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length > 254 || v.IndexOfAny([' ', '\t', '\r', '\n']) >= 0)
        {
            return false;
        }

        var at = v.LastIndexOf('@');
        return at > 0 && at == v.IndexOf('@') && at + 1 < v.Length && TryNormalizeDomain(v[(at + 1)..]) is not null;
    }

    private static bool HasUnicode(string value) => value.Any(c => c > 127);

    private static bool IsIpLiteral(string host) => IPAddress.TryParse(host, out _);

    /// <summary>The remediation line for a failed attempt: the CAP_NET_BIND_SERVICE / install-service hint when the
    /// failure names a bind problem — including the EACCES the unprivileged <c>idnet</c> user hits on :443 — and the
    /// service's own repair text otherwise (the CA sentence plus the :80/:443 reachability + ufw hint). Task 01 publishes
    /// a bind failure as an error state instead of letting it escape, so the mapping keys on that published shape.</summary>
    internal static string Remediation(TlsState.Error error) =>
        IsBindDenied(error.Message) ? BindDeniedRemediation : error.Remediation;

    /// <summary>The same mapping for a raw exception (<paramref name="fallback"/> answers for every other failure): the
    /// defensive guard around <see cref="TlsService.Start"/>, which must never take the process down over a privileged
    /// port it is not allowed to bind.</summary>
    internal static string Remediation(Exception error, string fallback) =>
        IsBindDenied(error) ? BindDeniedRemediation : fallback;

    /// <summary>True when a failure sentence names a refused/occupied bind — the task-01 shape ("cannot bind the public
    /// TLS host: …") plus the runtime texts of EACCES / EADDRINUSE on Linux and Windows.</summary>
    internal static bool IsBindDenied(string? message) =>
        message is not null
        && (message.Contains("cannot bind the public TLS host", StringComparison.Ordinal)
            || message.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
            || message.Contains("access is denied", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not permitted", StringComparison.OrdinalIgnoreCase) // "operation not permitted" / "operation is not permitted"
            || message.Contains("already in use", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for the exceptions a privileged bind throws when the process may not do it:
    /// <see cref="UnauthorizedAccessException"/> (the .NET shape of EACCES on a port below 1024) and a
    /// <see cref="SocketException"/> carrying access-denied / address-in-use; anything else is judged by its message.</summary>
    internal static bool IsBindDenied(Exception? error) => error switch
    {
        null => false,
        UnauthorizedAccessException => true,
        SocketException { SocketErrorCode: SocketError.AccessDenied or SocketError.AddressAlreadyInUse } => true,
        _ => IsBindDenied(error.Message),
    };
}
