using System.Globalization;
using System.Text;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Core.Logging;

namespace IdNet.Client.Diagnostics;

/// <summary>Everything <see cref="DiagReportBuilder"/> may render — a plain, typed input so the builder is hermetically
/// testable (no DesktopApp, no sockets) and the secret invariant holds <b>by construction</b>: only these whitelisted
/// fields exist to render, the report never reflects or <c>ToString()</c>s a broader live object. The producer
/// (<c>GET /api/diag/report</c>) projects them from the running app at call time.</summary>
public sealed record DiagReportInput(
    string Version,
    string Os,
    string? ProfileName,
    string? ServerHost,
    // ## state — the whitelisted projection of what /api/state carries (typed, so "whitelist" is the compiler, not a filter).
    string State,
    string Status,
    string? OverlayIp,
    string? Subnet,
    string? NodeId,
    bool LeakGuard,
    bool ExitNode,
    string? Transport,
    // ## dns — configured truth from routing settings + the live 1 Hz frame (null when idle: the section then says so).
    string DnsConfiguredMode,
    IReadOnlyList<string>? DnsProviders,
    StatsSnapshot? Stats,
    // ## doctor — the most recent completed run, null before the first one.
    DiagRunReport? LastDiagRun,
    // ## platform — the two desktop probe verdicts, null = this platform answers nothing.
    DnsRedirectObserved? Redirect,
    string? GuardDetail,
    // ## logs — the app log ring at call time; the builder picks warn/error ≤ 24 h + stats heartbeats near the worst hour.
    IReadOnlyList<LogEntry>? LogTail,
    DateTime NowUtc);

/// <summary>The one-download AI-ready diagnostic report (plan #171): a single Markdown document another agent can reason
/// over without the app — header (stamp/version/OS/profile/server), state, the DNS frame with the #171 counters, the last
/// doctor run, the raw platform probe verdicts, and the warn/error tail of the last 24 h (plus a handful of <c>stats:</c>
/// heartbeats nearest the worst hour). Sections render in a fixed order, keys in lowerCamelCase like the API wire the UI
/// already speaks, UTF-8, LF. The logs section is capped at <see cref="LogsBudgetBytes"/> (the rest of the document is
/// header-slack by construction: the cap only bounds the log block); truncated older lines are announced by the final
/// <c>[… truncated N earlier lines …]</c> marker.</summary>
public static class DiagReportBuilder
{
    /// <summary>UTF-8 byte budget for the log block alone (rendered lines, newest first); the marker line is free.</summary>
    public const int LogsBudgetBytes = 256 * 1024;

    /// <summary>How many debug <c>stats:</c> heartbeat lines ride along at most — enough to see 1 Hz counters move, few
    /// enough that the document stays small.</summary>
    public const int HeartbeatLimit = 5;

    /// <summary>The attachment name for a report stamped <paramref name="nowUtc"/> — the stamp doubles as the sort key.</summary>
    public static string FileName(DateTime nowUtc) =>
        $"idnet-diag-{nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.md";

    /// <summary>Renders the whole document. Never throws for null optional inputs — every unknown says so in words, so a
    /// reader (human or model) can tell "absent" from "broken".</summary>
    public static string Build(DiagReportInput input)
    {
        var sb = new StringBuilder();
        sb.Append("# idnet diagnostic report\n\n");
        kv(sb, "stamp", input.NowUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        kv(sb, "version", input.Version);
        kv(sb, "os", input.Os);
        kv(sb, "profile", input.ProfileName ?? "(none)");
        kv(sb, "server", input.ServerHost ?? "(unknown)");

        sb.Append("\n## state\n\n");
        kv(sb, "state", input.State);
        kv(sb, "status", input.Status);
        kv(sb, "overlayIp", input.OverlayIp ?? "(none)");
        kv(sb, "subnet", input.Subnet ?? "(none)");
        kv(sb, "nodeId", input.NodeId ?? "(none)");
        kv(sb, "leakGuard", input.LeakGuard ? "armed" : "off");
        kv(sb, "exitNode", input.ExitNode ? "yes" : "no");
        kv(sb, "transport", input.Transport ?? "(idle)");

        sb.Append("\n## dns\n\n");
        var frame = input.Stats?.Dns;
        kv(sb, "configured", input.DnsConfiguredMode);
        kv(sb, "effective", frame?.DnsMode ?? input.DnsConfiguredMode + " (no live resolver to say otherwise)");
        if (frame is null)
        {
            sb.Append("resolver: not running (no session or degraded to system) — counters below are unavailable while idle\n");
        }
        else
        {
            kv(sb, "resolver", $"{frame.Mode} at {frame.BindAddress ?? "?"}:{frame.Port}");
            kv(sb, "bindAddress", frame.BindAddress ?? "(unknown)");
            kv(sb, "redirectInstalled", frame.RedirectInstalled ? "yes" : "NO — system DNS is not pointed at this resolver");
            kv(sb, "chain", frame.DnsProviders is { Count: > 0 } chain ? string.Join(", ", chain) : "(default preset)");
            kv(sb, "pinned", $"{frame.DnsPinned?.Sum(p => p.Count) ?? 0} address(es)" +
                (frame.DnsPinned is { Count: > 0 } pins ? $" — {string.Join(" | ", pins.Select(p => string.Join(",", p)))}" : string.Empty));
            kv(sb, "forwarded", frame.ForwardedQueries.ToString(CultureInfo.InvariantCulture));
            kv(sb, "failedForwards", frame.FailedForwards.ToString(CultureInfo.InvariantCulture));
            kv(sb, "answeredLocal", frame.AnsweredLocal.ToString(CultureInfo.InvariantCulture));
            kv(sb, "cacheHits", frame.CacheHits?.ToString(CultureInfo.InvariantCulture) ?? "?");
            kv(sb, "staleHits", frame.StaleHits?.ToString(CultureInfo.InvariantCulture) ?? "?");
            kv(sb, "receiveErrors", frame.ReceiveErrors?.ToString(CultureInfo.InvariantCulture) ?? "?"); // plan #171: non-zero + a live session = the loop survived faults (pre-#171 builds: the loop died instead)
            kv(sb, "lastForwarderError", frame.DoH is { LastErrorMessage: { Length: > 0 } e }
                ? $"{e}" + (frame.DoH.LastErrorAtUtc is { } at ? $" (at {at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)})" : string.Empty)
                : "(none recorded)");
        }

        sb.Append("\n## doctor\n\n");
        if (input.LastDiagRun is not { } run)
        {
            sb.Append("no run yet — open Diagnostics → run (or `idnet doctor`), then re-download this report\n");
        }
        else
        {
            sb.Append($"run started {run.StartedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)} in {run.DurationMs.ToString("0", CultureInfo.InvariantCulture)} ms\n\n");
            foreach (var layer in run.Layers)
            {
                foreach (var c in layer.Checks)
                {
                    sb.Append($"- {c.Id} · {c.Status.ToString().ToLowerInvariant()} · {c.Detail}\n");
                    if (c.Hint is { Length: > 0 })
                    {
                        sb.Append($"  hint: {c.Hint}\n");
                    }
                }
            }
        }

        sb.Append("\n## platform\n\n");
        kv(sb, "redirect", input.Redirect?.Detail ?? "not probeable on this platform");
        kv(sb, "guard", input.GuardDetail ?? "not probeable on this platform");

        sb.Append("\n## logs\n\n");
        AppendLogs(sb, input);
        return sb.ToString();
    }

    /// <summary>Warn/error lines of the last 24 h, newest first, under the byte budget with a trailing truncation marker;
    /// then up to <see cref="HeartbeatLimit"/> debug <c>stats:</c> heartbeats from the busiest warn/error hour. Debug/trace
    /// never ride otherwise — the ring is 500 lines and the file goes to a stranger's model.</summary>
    private static void AppendLogs(StringBuilder sb, DiagReportInput input)
    {
        var entries = input.LogTail ?? [];
        var since = input.NowUtc - TimeSpan.FromHours(24);
        var noisy = entries
            .Where(e => (e.Level == LogLevel.Warn || e.Level == LogLevel.Error) && e.TimestampUtc >= since)
            .OrderByDescending(e => e.TimestampUtc)
            .ToList();

        var kept = new List<string>(noisy.Count);
        var budget = LogsBudgetBytes;
        var dropped = 0;
        foreach (var e in noisy)
        {
            var line = e.Render(); // the canonical on-disk form ([ISO-Z] [level] message) — a reader who saw one log file recognizes both
            if (line.Length > budget)
            {
                dropped++;
                continue;
            }

            budget -= line.Length;
            kept.Add(line);
        }

        if (kept.Count == 0)
        {
            sb.Append(dropped == 0
                ? "(no warn/error lines in the last 24 h)\n"
                : $"(every one of {dropped} warn/error lines exceeds the log budget)\n");
        }
        else
        {
            foreach (var line in kept)
            {
                sb.Append(line).Append('\n');
            }

            if (dropped > 0)
            {
                sb.Append($"[… truncated {dropped} earlier lines …]\n");
            }
        }

        var heartbeats = entries
            .Where(e => e.Level == LogLevel.Debug && e.Message.StartsWith("stats:", StringComparison.Ordinal) && e.TimestampUtc >= since)
            .ToList();
        if (heartbeats.Count > 0)
        {
            // The hour where things went loudest — the 1 Hz heartbeats closest to the incident are the ones worth their bytes.
            var busiestHour = noisy.Count > 0
                ? noisy.GroupBy(e => e.TimestampUtc.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture)).MaxBy(g => g.Count())!.Key
                : heartbeats[^1].TimestampUtc.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture);
            foreach (var e in heartbeats.Where(e => e.TimestampUtc.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture) == busiestHour).TakeLast(HeartbeatLimit))
            {
                sb.Append(e.Render()).Append('\n');
            }
        }
    }

    private static void kv(StringBuilder sb, string key, string value) => sb.Append($"{key}: {value}\n");
}
