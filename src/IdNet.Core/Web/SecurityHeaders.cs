namespace IdNet.Core.Web;

/// <summary>#279: the baseline security headers BOTH embedded web servers (the server admin surface — API, SPA, public
/// join/downloads, mesh host — and the client web UI) emit on every response. Values live in one place so the two response
/// pipelines stay byte-identical. Deliberately NO CSP: both SPAs ship as single-file bundles with inline scripts, so the
/// honest policy would need <c>unsafe-inline</c> (theater) while a strict one would break the UI — transport/edge hardening
/// stays documented as the reverse proxy's job. Applied by each server's own middleware: headers land before any inner
/// handler runs, so 401/404/407 responses carry them too.</summary>
public static class SecurityHeaders
{
    /// <summary>The trio as (name, value) pairs — the single source of truth both web surfaces emit.</summary>
    public static readonly (string Name, string Value)[] Trio =
    [
        ("X-Frame-Options", "DENY"),            // nothing here is embeddable — the public join/downloads pages are designed for direct use (#279: revisit per page if embedding ever ships)
        ("X-Content-Type-Options", "nosniff"),  // the served bytes are exactly the type we say — no MIME sniffing
        ("Referrer-Policy", "same-origin"),     // tokens ride query strings (?token= on SSE) — never leak a URL to a third party via Referer
    ];
}
