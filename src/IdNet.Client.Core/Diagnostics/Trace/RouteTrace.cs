using System.Text;
using System.Text.Json.Serialization;

namespace IdNet.Client.Diagnostics.Trace;

/// <summary>The URL a route trace requests (spec #300): <c>http</c>/<c>https</c> only, no userinfo, the default port filled in.
/// <see cref="Path"/> is the absolute path; the query is kept for the probe only (<see cref="Query"/>, never serialized) — the
/// API and the report show <see cref="Display"/>, which elides every query value.</summary>
public sealed record RouteTraceTarget(string Scheme, string Host, int Port, string Path)
{
    public const string ErrEnterUrl = "enter an http(s) URL";
    public const string ErrUserInfo = "user:pass@ is not accepted";
    public const string ErrIpv6 = "an IPv6 address cannot be traced — the data plane is IPv4";

    /// <summary>The raw query the probe sends (with its leading <c>?</c>, or empty). Not part of the API JSON: query values
    /// may carry tokens, so only <see cref="Display"/> leaves the process.</summary>
    [JsonIgnore]
    public string Query { get; init; } = "";

    /// <summary><c>scheme://host:port/path</c>, the query reduced to its keys (<c>?a=…&amp;b=…</c>).</summary>
    public string Display => $"{Scheme}://{Host}:{Port}{Path}{ElidedQuery(Query)}";

    /// <summary>Whether the host is a mesh name (<c>&lt;device&gt;.&lt;network&gt;.idnet</c>) the mesh directory answers.</summary>
    [JsonIgnore]
    public bool IsMeshName => Host.EndsWith(".idnet", StringComparison.Ordinal);

    /// <summary>Parses what the user typed. Accepts an absolute <c>http</c>/<c>https</c> URL with a host; refuses anything
    /// else with <see cref="ErrEnterUrl"/>, a <c>user:pass@</c> part with <see cref="ErrUserInfo"/> and an IPv6 literal with
    /// <see cref="ErrIpv6"/>. The host is lower-cased in its IDN (punycode) form; the fragment is dropped.</summary>
    public static bool TryParse(string? raw, out RouteTraceTarget target, out string error)
    {
        target = new RouteTraceTarget("", "", 0, "");
        error = ErrEnterUrl;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (uri.UserInfo.Length > 0)
        {
            error = ErrUserInfo;
            return false;
        }

        if (uri.HostNameType == UriHostNameType.IPv6)
        {
            error = ErrIpv6;
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return false;
        }

        target = new RouteTraceTarget(uri.Scheme, host, uri.Port, uri.AbsolutePath) { Query = uri.Query };
        error = "";
        return true;
    }

    /// <summary><c>?a=1&amp;b=2</c> → <c>?a=…&amp;b=…</c>; a part without <c>=</c> (a bare token) → <c>…</c>; empty stays empty.</summary>
    internal static string ElidedQuery(string query)
    {
        var q = query.TrimStart('?');
        if (q.Length == 0)
        {
            return "";
        }

        var sb = new StringBuilder("?");
        var first = true;
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!first)
            {
                sb.Append('&');
            }

            first = false;
            var eq = part.IndexOf('=');
            if (eq < 0)
            {
                sb.Append('…');
            }
            else
            {
                sb.Append(part[..eq]).Append("=…");
            }
        }

        return sb.ToString();
    }
}

/// <summary>One completed route trace (spec #300) — the API JSON of <c>POST /api/diag/trace</c> (camelCase) and the
/// report's source. <see cref="Target"/> carries only the elided display form of the URL's query.</summary>
public sealed record RouteTrace(string TraceId, DateTime StartedUtc, int DurationMs, RouteTraceTarget Target,
    TraceSession Session, TraceDns Dns, TracePrediction Predicted, TraceObservation Observed, TraceProbe Probe,
    IReadOnlyList<TraceHop> Hops, TraceVerdict Verdict);

/// <summary>The session the trace ran on: the EFFECTIVE DNS mode (<c>dns-forwarding</c> | <c>system</c>), the data-plane
/// transport, the runtime preferred gateway and the table's <c>Default</c> (null = auto), and the table's content
/// fingerprint before and after the trace — different means the table changed mid-trace.</summary>
public sealed record TraceSession(string DnsMode, string Transport, string? PreferredGateway, string? Default,
    string PolicyFingerprintBefore, string PolicyFingerprintAfter);

/// <summary>How the host resolved: <see cref="Resolver"/> is <c>mesh-directory</c> (a <c>*.idnet</c> name), <c>forwarder</c>
/// (the session's <c>dns-forwarding</c> chain — <see cref="AnsweredBy"/> names the entry, <see cref="FromCache"/> a cache
/// hit), <c>os</c> (the OS resolver — <see cref="AnsweredBy"/> lists the detected system servers) or <c>literal</c> (the URL
/// named an IPv4 address). <see cref="Addresses"/> are every address in answer order; <see cref="ProbedAddress"/> is the
/// first IPv4 one (null when there is none). <see cref="ObservedDomains"/> are the names the session's observation maps the
/// probed address to — what domain rows match on. <see cref="MappedBefore"/> says whether that mapping predates the trace's
/// own lookup (spec #312): false means the trace observed the name itself, so the matched row is not proof that ordinary app
/// traffic reaches it.</summary>
public sealed record TraceDns(string Resolver, string? AnsweredBy, bool FromCache, int DurationMs, IReadOnlyList<string> Addresses,
    string? ProbedAddress, IReadOnlyList<string> ObservedDomains, bool MappedBefore, string? Error)
{
    public const string ResolverMeshDirectory = "mesh-directory";
    public const string ResolverForwarder = "forwarder";
    public const string ResolverOs = "os";
    public const string ResolverLiteral = "literal";
}

/// <summary>The prediction (spec #300 decision 3): the packet path's own walk for the probed address plus the kernel layer.
/// <see cref="Layer"/>: <c>kernel-local</c> | <c>tunnel</c> | <c>mesh</c>. <see cref="Action"/>: <c>gateway</c> | <c>local</c> |
/// <c>block</c> | <c>none</c> | <c>mesh</c> (an overlay destination). <see cref="Source"/>: <c>row</c> | <c>preferred</c> |
/// <c>default</c> | <c>anchor</c> | <c>first-available</c> | <c>none</c> | <c>overlay</c>. <see cref="RowIndex"/> is the 0-based file
/// index of the deciding row.</summary>
public sealed record TracePrediction(string Layer, string Action, string Source, int? RowIndex, string? NodeId, string? NodeName,
    IReadOnlyList<TraceStep> Steps)
{
    public const string LayerKernelLocal = "kernel-local";
    public const string LayerTunnel = "tunnel";
    public const string LayerMesh = "mesh";
}

/// <summary>One step of the prediction: the 0-based row index (null for a session or tail step), what it was, its outcome.</summary>
public sealed record TraceStep(int? RowIndex, string What, string Outcome);

/// <summary>The engine's own verdict for the probe's flow (spec #300 decision 4): whether the TUN-packet path saw it at all,
/// the first outbound packet's verdict (<c>peer</c> | <c>reflected</c> | <c>refused</c> | <c>no-route</c>), the node it went to
/// (and its name) and the flow's packets each way.</summary>
public sealed record TraceObservation(bool SeenByEngine, string? Verdict, string? NodeId, long PacketsOut, long PacketsIn)
{
    /// <summary>The observed node's name, when it is a known peer or gateway.</summary>
    public string? NodeName { get; init; }
}

/// <summary>The HTTP probe (spec #300 decision 1): connect / TLS timings (null when the phase never completed or, for TLS,
/// on plain http), the HTTP status of the answer (any status = answered), the not-followed redirect's <c>Location</c>, the
/// total time and the error that ended an unanswered probe.</summary>
public sealed record TraceProbe(int? ConnectMs, int? TlsMs, int? HttpStatus, string? Location, int TotalMs, string? Error)
{
    /// <summary>A probe that never ran (no address to probe).</summary>
    public static TraceProbe NotRun(string why) => new(null, null, null, null, 0, why);
}

/// <summary>One hop of the path view: <see cref="Kind"/> <c>device</c> | <c>dns</c> | <c>layer</c> | <c>rule</c> | <c>exit</c> |
/// <c>destination</c>; <see cref="Status"/> <c>pass</c> | <c>warn</c> | <c>fail</c> | <c>skip</c>.</summary>
public sealed record TraceHop(string Kind, string Label, string Status, string? Detail);

/// <summary>The verdict (spec #300 decision 5): <c>ok</c> | <c>blocked</c> | <c>problem</c>, with every problem in words.</summary>
public sealed record TraceVerdict(string Status, IReadOnlyList<string> Problems)
{
    public const string Ok = "ok";
    public const string Blocked = "blocked";
    public const string Problem = "problem";
}

/// <summary>What <see cref="RouteTracer.RunAsync"/> answers: the trace, or why none ran (the API's 409 text).</summary>
public readonly record struct RouteTraceOutcome(RouteTrace? Trace, string? Refused);
