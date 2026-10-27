using IdNet.Client.Storage;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DataPlane probe over the peer directory (plan diagnostics-doctor-page check #6): every directory peer gets one
/// summary line — online flag with lastSeen freshness and its UDP path (<c>direct &lt;ep&gt;</c> when a confirmed endpoint
/// exists, else <c>relay</c> while replies are pinned to the server path, else a learned candidate, else no path at all).
/// Path state comes from <see cref="DiagContext.PeerPathsProvider"/>, the read-only join of the state projection with the
/// engine's own endpoint dump (the data behind the debug line <c>udp: endpoints for &lt;peer&gt; …</c>). Because local drop
/// counters only speak through movement, drops are sampled twice through the same seams as data-plane-health
/// (<see cref="DiagContext.StatsSnapshotProvider"/> / <see cref="DiagContext.SampleDelay"/>) and any growth is named in
/// Detail with counts. Status: pass = every online peer has some live path and nothing grew; warn = offline peers listed,
/// an online peer holds no path, or drop counters grew; skip = connected against an empty directory (nothing to trace) or
/// no state source. Never Fail: per-peer path trouble says nothing about the layers above.</summary>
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
            return Result(DiagStatus.Skip, "no live peer-directory/endpoint state to inspect", null);
        }

        if (peers.Count == 0)
        {
            return Result(DiagStatus.Skip, "connected with an empty mesh directory — no peers to trace", null);
        }

        // Two samples across the spacing window; growth in any local drop reason means frames die on their way to a peer.
        StatsDrops? first = ctx.StatsSnapshotProvider?.Invoke() is StatsSnapshot s1 ? s1.Session?.Drops : null;
        Func<TimeSpan, CancellationToken, Task> delay = ctx.SampleDelay ?? ((d, c) => Task.Delay(d, c));
        await delay(_sampleSpacing, ct).ConfigureAwait(false);
        StatsDrops? second = ctx.StatsSnapshotProvider?.Invoke() is StatsSnapshot s2 ? s2.Session?.Drops : null;
        IReadOnlyList<string> grown = first is { } from && second is { } to ? Growing(from, to) : [];

        var lines = new List<string>();
        int offline = 0, pathless = 0;
        foreach (var p in peers)
        {
            bool hasPath = !string.IsNullOrEmpty(p.DirectEndpoint) || p.LastRxViaRelay || p.CandidateEndpoints.Count > 0;
            string path = !string.IsNullOrEmpty(p.DirectEndpoint) ? $"direct {p.DirectEndpoint}"
                : p.LastRxViaRelay ? "relay"
                : p.CandidateEndpoints.Count > 0 ? $"candidate [{string.Join(" ", p.CandidateEndpoints)}]"
                : "no-path";
            if (!p.Online)
            {
                offline++; // still listed with its last-known path: the FM6/FM8 story starts from here
                lines.Add($"{p.Name}: offline ({Ago(p.LastSeenUtc)}), last path {path}");
            }
            else
            {
                if (!hasPath)
                {
                    pathless++; // online but we hold no endpoint and never exchanged a frame — nothing routes to it yet
                }

                lines.Add($"{p.Name}: online, {path}");
            }
        }

        var detail = string.Join("; ", lines) + (grown.Count > 0
            ? $"; drops grew over {_sampleSpacing.TotalSeconds:F0} s: {string.Join(", ", grown)}"
            : first is null || second is null
                ? "; drop counters not observed (no live session sample)"
                : "; drop counters stable");

        if (offline == 0 && pathless == 0 && grown.Count == 0)
        {
            return Result(DiagStatus.Pass, detail, null);
        }

        var hints = new List<string>();
        if (pathless > 0 || grown.Any(g => g.StartsWith("no-peer", StringComparison.Ordinal) || g.StartsWith("auth-failed", StringComparison.Ordinal)))
        {
            hints.Add("FM5: an online peer with no working path or growing no-peer/auth-failed drops usually means handshakes looping at a stale endpoint after its restart — check the debug lines (`udp: endpoints for <peer>`, the dual-send recovery) and wait for the directory refresh");
        }

        if (offline > 0)
        {
            hints.Add("FM8: directory 'offline' can lag process reality — confirm on the peer's own host before blaming the mesh");
        }

        if (hints.Count == 0)
        {
            hints.Add("growing local drop counters mean frames die before reaching peers — match the reasons in Detail against the per-peer paths above");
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
