using System.Globalization;
using System.Text;
using IdNet.Client.App;
using IdNet.Core;
using IdNet.Core.Logging;

namespace IdNet.Client.Diagnostics.Trace;

/// <summary>Everything <see cref="RouteTraceReportBuilder"/> may render (spec #300 decision 7) — a plain typed input, so the
/// report is secret-free <b>by construction</b> like <see cref="DiagReportInput"/>: no key, token or profile secret has a
/// field here, and the URL exists only in its elided display form (query values never leave the process).</summary>
public sealed record RouteTraceReportInput(
    string Version,
    string Os,
    string? ProfileName,
    string? ServerHost,
    string State,
    RouteTrace Trace,
    RouteTraceSnapshot? Snapshot)
{
    /// <summary>Projects the running app and its last trace (with the snapshot captured when that trace ended).</summary>
    public static RouteTraceReportInput From(DesktopApp app, RouteTrace trace) => new(
        AppVersion.Current,
        System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        app.Engine.ProfileLabel,
        app.ActiveProfile?.Host,
        app.Engine.State.ToString().ToLowerInvariant(),
        trace,
        ReferenceEquals(app.RouteTracer.Last, trace) ? app.RouteTracer.LastSnapshot : null);
}

/// <summary>The one-file route-trace report (spec #300 decision 7): a Markdown document a human or an AI agent can debug
/// from without the app — Session, Target, DNS, Routing table, Gateways, Prediction, Observation, Probe, Verdict, Logs, in
/// that order. UTF-8, LF. The Logs section (every line of the trace window plus warn/error of the last 15 min) is capped at
/// <see cref="LogsBudgetBytes"/>, newest kept, with a truncation marker.</summary>
public static class RouteTraceReportBuilder
{
    /// <summary>UTF-8 byte budget for the log block alone.</summary>
    public const int LogsBudgetBytes = 64 * 1024;

    /// <summary>The attachment name for a trace started at <paramref name="startedUtc"/>.</summary>
    public static string FileName(DateTime startedUtc) =>
        $"idnet-trace-{startedUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.md";

    /// <summary>Renders the whole document. Never throws for null optional inputs.</summary>
    public static string Build(RouteTraceReportInput input)
    {
        var t = input.Trace;
        var snap = input.Snapshot;
        var sb = new StringBuilder();
        sb.Append("# idnet route trace\n\n");
        Kv(sb, "trace", t.TraceId);
        Kv(sb, "started", Iso(t.StartedUtc));
        Kv(sb, "duration", $"{N(t.DurationMs)} ms");
        Kv(sb, "verdict", t.Verdict.Status);

        sb.Append("\n## Session\n\n");
        Kv(sb, "version", input.Version);
        Kv(sb, "os", input.Os);
        Kv(sb, "profile", input.ProfileName ?? "(none)");
        Kv(sb, "server", input.ServerHost ?? "(unknown)");
        Kv(sb, "state", input.State);
        Kv(sb, "transport", t.Session.Transport);
        Kv(sb, "dnsMode", t.Session.DnsMode);
        Kv(sb, "dnsChain", snap?.Facts.DnsChain is { Count: > 0 } chain ? string.Join(", ", chain) : "(none — not forwarding)");
        Kv(sb, "preferredGateway", t.Session.PreferredGateway ?? "(auto)");
        Kv(sb, "default", t.Session.Default ?? "(auto)");
        Kv(sb, "tableFingerprint", t.Session.PolicyFingerprintBefore == t.Session.PolicyFingerprintAfter
            ? t.Session.PolicyFingerprintBefore
            : $"{t.Session.PolicyFingerprintBefore} → {t.Session.PolicyFingerprintAfter} (CHANGED during the trace)");
        sb.Append("note: app rows are not evaluated — the probe carries no app identity\n");

        sb.Append("\n## Target\n\n");
        Kv(sb, "url", t.Target.Display);
        Kv(sb, "host", t.Target.Host);
        Kv(sb, "port", N(t.Target.Port));

        sb.Append("\n## DNS\n\n");
        Kv(sb, "resolver", t.Dns.Resolver);
        Kv(sb, "answeredBy", t.Dns.AnsweredBy ?? "(n/a)");
        Kv(sb, "fromCache", t.Dns.FromCache ? "yes" : "no");
        Kv(sb, "duration", $"{N(t.Dns.DurationMs)} ms");
        Kv(sb, "addresses", t.Dns.Addresses.Count > 0 ? string.Join(", ", t.Dns.Addresses) : "(none)");
        Kv(sb, "probedAddress", t.Dns.ProbedAddress ?? "(none)");
        Kv(sb, "observedDomains", t.Dns.ObservedDomains.Count > 0 ? string.Join(", ", t.Dns.ObservedDomains) : "(none)");
        Kv(sb, "mappedBefore", t.Dns.MappedBefore ? "yes" : "no"); // spec #312: no = this trace's own lookup created the mapping
        Kv(sb, "systemDns", snap?.SystemDns is { Count: > 0 } sys ? string.Join(", ", sys) : "(not detected)");
        Kv(sb, "error", t.Dns.Error ?? "(none)");

        sb.Append("\n## Routing table\n\n");
        if (snap is null)
        {
            sb.Append("(not captured)\n");
        }
        else
        {
            if (snap.Table.Count == 0)
            {
                sb.Append("(no rows)\n");
            }

            foreach (var r in snap.Table)
            {
                var node = r.NodeId is { } id ? $" {NameOrId(id, snap.Gateways)}" : "";
                sb.Append($"- #{N(r.Index + 1)} [{(r.Enabled ? "on" : "off")}] {r.Kind} `{r.Match}` → {r.Action}{node}\n");
            }
        }

        Kv(sb, "default", t.Session.Default is { } d ? (snap is null ? d : NameOrId(d, snap.Gateways)) : "auto");
        Kv(sb, "preferredGateway", t.Session.PreferredGateway is { } pg ? (snap is null ? pg : NameOrId(pg, snap.Gateways)) : "(auto)");

        sb.Append("\n## Gateways\n\n");
        if (snap is null || snap.Gateways.Count == 0)
        {
            sb.Append(snap is null ? "(not captured)\n" : "(none advertised)\n");
        }
        else
        {
            foreach (var g in snap.Gateways)
            {
                sb.Append($"- {(g.Name.Length > 0 ? g.Name : "(unnamed)")} · {g.NodeId} · {(g.Online ? "online" : "offline")} · lastSeen {(g.LastSeenUtc is { } ls ? Iso(ls) : "(unknown)")} · {(g.Approved ? "approved" : "not advertised")}\n");
            }
        }

        sb.Append("\n## Prediction\n\n");
        var p = t.Predicted;
        Kv(sb, "layer", p.Layer);
        Kv(sb, "action", p.Action);
        Kv(sb, "source", p.Source + (p.RowIndex is { } ri ? $" #{N(ri + 1)}" : ""));
        Kv(sb, "node", p.NodeId is { } pn ? $"{p.NodeName ?? "(unnamed)"} ({pn})" : "(none)");
        sb.Append("steps:\n");
        foreach (var s in p.Steps)
        {
            sb.Append($"- {(s.RowIndex is { } sr ? $"row #{N(sr + 1)} " : "")}{s.What} — {s.Outcome}\n");
        }

        sb.Append("\n## Observation\n\n");
        var o = t.Observed;
        Kv(sb, "seenByEngine", o.SeenByEngine ? "yes" : "no");
        Kv(sb, "verdict", o.Verdict ?? "(none)");
        Kv(sb, "node", o.NodeId is { } on ? $"{o.NodeName ?? "(unnamed)"} ({on})" : "(none)");
        Kv(sb, "packetsOut", o.PacketsOut.ToString(CultureInfo.InvariantCulture));
        Kv(sb, "packetsIn", o.PacketsIn.ToString(CultureInfo.InvariantCulture));

        sb.Append("\n## Probe\n\n");
        var pr = t.Probe;
        Kv(sb, "connect", pr.ConnectMs is { } c ? $"{N(c)} ms" : "(not completed)");
        Kv(sb, "tls", pr.TlsMs is { } tl ? $"{N(tl)} ms" : t.Target.Scheme == Uri.UriSchemeHttps ? "(not completed)" : "(plain http)");
        Kv(sb, "httpStatus", pr.HttpStatus is { } st ? N(st) : "(no answer)");
        Kv(sb, "location", pr.Location is { } loc ? $"{ElideUrl(loc)} (not followed)" : "(none)");
        Kv(sb, "total", $"{N(pr.TotalMs)} ms");
        Kv(sb, "error", pr.Error ?? "(none)");

        sb.Append("\n## Verdict\n\n");
        Kv(sb, "status", t.Verdict.Status);
        if (t.Verdict.Problems.Count == 0)
        {
            sb.Append("problems: (none)\n");
        }
        else
        {
            sb.Append("problems:\n");
            foreach (var x in t.Verdict.Problems)
            {
                sb.Append($"- {x}\n");
            }
        }

        sb.Append("path:\n");
        foreach (var h in t.Hops)
        {
            sb.Append($"- {h.Kind} · {h.Label} · {h.Status}{(h.Detail is { Length: > 0 } hd ? $" · {hd}" : "")}\n");
        }

        sb.Append("\n## Logs\n\n");
        AppendLogs(sb, snap?.Logs ?? []);
        return sb.ToString();
    }

    /// <summary>A URL (a <c>Location</c>, absolute or relative) as it may be rendered: the fragment and any <c>user:pass@</c>
    /// part dropped, every query value elided like the target's (<see cref="RouteTraceTarget.ElidedQuery"/>).</summary>
    public static string ElideUrl(string url)
    {
        var hash = url.IndexOf('#');
        var noFragment = hash < 0 ? url : url[..hash];
        var q = noFragment.IndexOf('?');
        var beforeQuery = q < 0 ? noFragment : noFragment[..q];
        var query = q < 0 ? "" : noFragment[q..];
        return WithoutUserInfo(beforeQuery) + RouteTraceTarget.ElidedQuery(query);
    }

    /// <summary>Drops a <c>user:pass@</c> part from the authority of <c>scheme://authority/…</c> or <c>//authority/…</c>.</summary>
    private static string WithoutUserInfo(string url)
    {
        var sep = url.IndexOf("//", StringComparison.Ordinal);
        if (sep < 0 || (sep > 0 && url[sep - 1] != ':'))
        {
            return url;
        }

        var start = sep + 2;
        var end = url.IndexOf('/', start);
        var authority = end < 0 ? url[start..] : url[start..end];
        var at = authority.LastIndexOf('@');
        return at < 0 ? url : url[..start] + url[(start + at + 1)..];
    }

    /// <summary>Newest lines first under the byte budget, re-ordered oldest first for reading, with a truncation marker.</summary>
    private static void AppendLogs(StringBuilder sb, IReadOnlyList<LogEntry> entries)
    {
        if (entries.Count == 0)
        {
            sb.Append("(no log lines in the trace window and no warn/error lines in the last 15 min)\n");
            return;
        }

        var kept = new List<string>();
        var budget = LogsBudgetBytes;
        var dropped = 0;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var line = entries[i].Render();
            var bytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytes > budget)
            {
                dropped = i + 1;
                break;
            }

            budget -= bytes;
            kept.Add(line);
        }

        if (dropped > 0)
        {
            sb.Append($"[… truncated {N(dropped)} earlier lines …]\n");
        }

        for (var i = kept.Count - 1; i >= 0; i--)
        {
            sb.Append(kept[i]).Append('\n');
        }
    }

    private static string NameOrId(string id, IReadOnlyList<TraceGateway> gateways) =>
        gateways.FirstOrDefault(g => g.NodeId == id) is { Name.Length: > 0 } g ? $"{g.Name} ({id})" : id;

    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Kv(StringBuilder sb, string key, string value) => sb.Append($"{key}: {value}\n");
}
