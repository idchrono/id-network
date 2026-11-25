using IdNet.Client.Storage;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DataPlane probe over the mesh peer list (plan diagnostics-doctor-page check #6): every listed peer gets one
/// summary line — its online flag, with lastSeen freshness when offline. Every data-plane frame rides the server, so there
/// path — a same-subnet peer on the direct line says <c>lan</c> (or <c>lan, direct</c> while an authenticated frame pinned
/// it), everything else <c>relay</c> (plan lan-direct #178); peer rows come from <see cref="DiagContext.PeerPathsProvider"/> (the state projection).
/// Because local drop counters only speak through movement, drops are sampled twice through the same seams as
/// data-plane-health (<see cref="DiagContext.StatsSnapshotProvider"/> / <see cref="DiagContext.SampleDelay"/>) and any
/// growth is named in Detail with counts. Status: pass = no offline peers and nothing grew; warn = offline peers listed or
/// drop counters grew; skip = connected against an empty peer list (nothing to trace) or no state source. Never Fail:
/// per-peer trouble says nothing about the layers above.</summary>
public sealed class PeerPathCheck : IDiagCheck
{
    private readonly TimeSpan _sampleSpacing;

    public PeerPathCheck(TimeSpan? sampleSpacing = null)
        => _sampleSpacing = sampleSpacing ?? TimeSpan.FromSeconds(2);

    public string Id => "peer-path";

    public DiagLayer Layer => DiagLayer.DataPlane;

    public string Title => "Peer paths and drop counters";

    public bool Gate => false; // one broken peer path does not make gateway egress above meaningless

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        if (ctx.PeerPathsProvider?.Invoke() is not { } peers)
        {
            return Result(DiagStatus.Skip, "no live peer state to inspect", null);
        }

        if (peers.Count == 0)
        {
            return Result(DiagStatus.Skip, "connected with an empty mesh peer list — no peers to trace", null);
        }

        // Two samples across the spacing window; growth in any local drop reason means frames die on their way to a peer.
        StatsDrops? first = ctx.StatsSnapshotProvider?.Invoke() is StatsSnapshot s1 ? s1.Session?.Drops : null;
        Func<TimeSpan, CancellationToken, Task> delay = ctx.SampleDelay ?? ((d, c) => Task.Delay(d, c));
        await delay(_sampleSpacing, ct).ConfigureAwait(false);
        StatsDrops? second = ctx.StatsSnapshotProvider?.Invoke() is StatsSnapshot s2 ? s2.Session?.Drops : null;
        IReadOnlyList<string> grown = first is { } from && second is { } to ? Growing(from, to) : [];

        var lines = new List<string>();
        int offline = 0;
        foreach (var p in peers)
        {
            if (!p.Online)
            {
                offline++; // still listed with its last-seen freshness: the FM6/FM8 story starts from here
                lines.Add($"{p.Name}: offline ({Ago(p.LastSeenUtc)})");
            }
            else
            {
                lines.Add($"{p.Name}: online — {(p.DirectActive ? "lan, direct" : p.SameSubnet ? "lan" : "relay")}"); // plan lan-direct #178: which way frames to this peer actually go
            }
        }

        var detail = string.Join("; ", lines) + (grown.Count > 0
            ? $"; drops grew over {_sampleSpacing.TotalSeconds:F0} s: {string.Join(", ", grown)}"
            : first is null || second is null
                ? "; drop counters not observed (no live session sample)"
                : "; drop counters stable");

        if (offline == 0 && grown.Count == 0)
        {
            return Result(DiagStatus.Pass, detail, null);
        }

        var hints = new List<string>();
        if (grown.Any(g => g.StartsWith("no-peer", StringComparison.Ordinal) || g.StartsWith("auth-failed", StringComparison.Ordinal)))
        {
            hints.Add("growing no-peer/auth-failed drops usually mean a peer's session went stale (e.g. after it restarted) and handshakes keep failing — check both peers' debug logs for handshake errors and wait for the peer list to refresh");
        }

        if (offline > 0)
        {
            hints.Add("FM8: the server's 'offline' flag can lag process reality — confirm on the peer's own host before blaming the mesh");
        }

        if (hints.Count == 0)
        {
            hints.Add("growing local drop counters mean frames die before reaching peers — match the reasons in Detail against the peers listed above");
        }

        return Result(DiagStatus.Warn, detail, string.Join(". ", hints));
    }

    /// <summary>The named drop reasons that increased between the two samples ("no-peer +3"), wire-style names.</summary>
    private static IReadOnlyList<string> Growing(StatsDrops from, StatsDrops to)
    {
        var grown = new List<string>();
        Add("no-peer", to.NoPeer - from.NoPeer);
        Add("no-exit", to.NoExit - from.NoExit);
        Add("unroutable", to.Unroutable - from.Unroutable);
        Add("queue-overflow", to.QueueOverflow - from.QueueOverflow);
        Add("auth-failed", to.RxAuthFailed - from.RxAuthFailed);
        Add("stale-sessions", to.StaleSessions - from.StaleSessions);
        Add("access-blocked", to.AccessBlocked - from.AccessBlocked);
        Add("spoofed-source", to.SpoofedSource - from.SpoofedSource);
        return grown;

        void Add(string name, long delta)
        {
            if (delta > 0)
            {
                grown.Add($"{name} +{delta}");
            }
        }
    }

    private static string Ago(DateTime? lastSeenUtc)
    {
        if (lastSeenUtc is not { } at)
        {
            return "never seen";
        }

        var d = DateTime.UtcNow - at; // a clock-skewed future stamp reads as "just now", never negative
        if (d < TimeSpan.Zero)
        {
            d = TimeSpan.Zero;
        }

        if (d < TimeSpan.FromMinutes(1))
        {
            return $"last seen {d.TotalSeconds:F0} s ago";
        }

        if (d < TimeSpan.FromHours(1))
        {
            return $"last seen {d.TotalMinutes:F0} min ago";
        }

        return d < TimeSpan.FromDays(1) ? $"last seen {d.TotalHours:F0} h ago" : $"last seen {d.TotalDays:F0} d ago";
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
