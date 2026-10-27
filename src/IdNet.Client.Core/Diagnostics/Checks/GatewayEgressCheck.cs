using System.Net;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>GatewayEgress probe (plan diagnostics-doctor-page check #7): locally originated HTTPS to an ip-echo rides
/// whatever routing exists, so with a gateway selected it must come back out of that gateway's uplink — the echo IP is the
/// positive proof the whole chain (TUN → capture → tunnel → gateway forwarding → internet → return) carries real traffic.
/// The selection reads the same source as <c>/api/gateways.activeGateway</c> through
/// <see cref="DiagContext.GatewayProvider"/>: none or mesh-only means nothing was supposed to leave and the check Skips.
/// Otherwise the probe walks the same echo URL list as the server's <c>PublicAddress</c> (<c>ifconfig.me/ip</c>, then
/// <c>api.ipify.org</c>) over <see cref="DiagContext.ProbeHandler"/>, inside its own hard sub-budget so the verdict lands
/// before the runner's per-check timeout can attribute "timed out" instead: no answer from any echo = Fail, the data plane
/// is blackholed — frames reach the gateway but nothing comes back, which points at the gateway host's own NAT/internet.</summary>
public sealed class GatewayEgressCheck : IDiagCheck
{
    /// <summary>The ip-echo chain reused from <c>src/IdNet.Server/Net/PublicAddress.cs</c>: first 200 whose body parses as an IP wins.</summary>
    private static readonly string[] EchoUrls = ["https://ifconfig.me/ip", "https://api.ipify.org"];

    /// <summary>Hard budget for the whole echo walk (both URLs): comfortably under the runner's default 5 s per-check
    /// timeout so a dead uplink produces this check's own "blackholed" verdict rather than a generic runner timeout.</summary>
    public static readonly TimeSpan DefaultProbeBudget = TimeSpan.FromSeconds(4);

    private readonly TimeSpan _probeBudget;

    public GatewayEgressCheck(TimeSpan? probeBudget = null)
        => _probeBudget = probeBudget ?? DefaultProbeBudget;

    public string Id => "gateway-egress";

    public DiagLayer Layer => DiagLayer.GatewayEgress;

    public string Title => "Internet egress through active gateway";

    public bool Gate => false; // only Health heuristics sit above, and they read stats counters not egress

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var gw = ctx.GatewayProvider?.Invoke();
        if (gw is null)
        {
            return Result(DiagStatus.Skip, "no gateway state available", null);
        }

        if (gw.MeshOnly)
        {
            return Result(DiagStatus.Skip, "mesh-only mode — no gateway selected, traffic never leaves the mesh", null);
        }

        if (gw.ActiveNodeId is not { Length: > 0 } active)
        {
            return Result(DiagStatus.Skip, "no gateway selected", null);
        }

        using var http = ctx.ProbeHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_probeBudget);
        var attempts = new List<string>();
        foreach (var url in EchoUrls)
        {
            try
            {
                using var response = await http.GetAsync(url, budget.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    attempts.Add($"{url} -> HTTP {(int)response.StatusCode}");
                    continue;
                }

                var text = (await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false)).Trim();
                if (IPAddress.TryParse(text, out var ip)) // any parseable IP proves egress — a LAN/NAT'd echo still left the tunnel
                {
                    return Result(DiagStatus.Pass, $"egress IP {ip} reached through gateway '{gw.ActiveName ?? active}'", null);
                }

                attempts.Add($"{url} answered '{text}' — not an IP");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
            }
            catch (OperationCanceledException)
            {
                attempts.Add($"{url} timed out"); // the sub-budget expired: every remaining attempt fails fast and the walk ends in Fail
            }
            catch (Exception e)
            {
                attempts.Add($"{url} failed: {e.Message}");
            }
        }

        return Result(DiagStatus.Fail,
            $"data plane blackholed: no ip-echo answer through gateway '{gw.ActiveName ?? active}' ({string.Join("; ", attempts)})",
            "frames reach the gateway but nothing comes back from the internet — check the gateway host's own uplink: NAT/iptables forwarding and whether that machine itself has working internet");
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
