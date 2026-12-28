using System.Net;
using System.Security.Cryptography;
using System.Text;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;

namespace IdNet.Client.Diagnostics.Trace;

/// <summary>The session facts a trace starts from (spec #300): whether it is an exit-node session, the EFFECTIVE DNS mode and
/// the live forwarder chain, the data-plane transport and the session's FROZEN exit target (#347 — the routing table's
/// <c>Default</c> as it stood at connect, reported as <see cref="Default"/>; <see cref="PreferredGateway"/> stays null: the
/// runtime pick is gone). Spec #312 adds whether ordinary traffic's names are actually observed
/// (<see cref="ObservationActive"/>) with the reason when
/// they are not, plus the observation ring as it stood when the trace STARTED — the evidence a domain row may be matched by
/// ordinary traffic rather than by the trace's own lookup.</summary>
public sealed record TraceSessionFacts(bool ExitNode, string DnsMode, IReadOnlyList<string> DnsChain, string Transport,
    string? PreferredGateway, string? Default,
    // Spec #312: the live DnsObservationStatus facts. Not the DNS mode: on macOS a dns-forwarding session whose redirect is
    // inert reports `system` as its effective mode either way, so only the observation flag says whether domain rows can work.
    bool ObservationActive = false, string? ObservationInertReason = null,
    // Spec #312: the observation ring (name → first IP → when) captured before the trace's own resolution fed the same map.
    IReadOnlyList<IpDomainMap.Observation>? ObservationBefore = null);

/// <summary>One row of the routing table as the report lists it (0-based <see cref="Index"/>, wire kind/action words).</summary>
public sealed record TraceTableRow(int Index, bool Enabled, string Kind, string Match, string Action, string? NodeId);

/// <summary>One gateway as the report lists it: advertised now (<see cref="Online"/>) or a known gateway peer that is not;
/// <see cref="Approved"/> = the server advertises it (the server advertises only approved gateway claims, #213).</summary>
public sealed record TraceGateway(string NodeId, string Name, bool Online, DateTime? LastSeenUtc, bool Approved);

/// <summary>Everything a <see cref="RouteTracer"/> reads from the running client (spec #300) — the engine seam that keeps the
/// tracer hermetically testable. The production host (<see cref="AppRouteTraceHost"/>) passes through to
/// <see cref="Engine"/> and the routing settings; tests fake it.</summary>
public interface IRouteTraceHost
{
    /// <summary>Why this host cannot trace at all ("route trace is desktop-only"), or null.</summary>
    string? Unsupported { get; }

    /// <summary>The live connected session's facts, or null while not connected.</summary>
    TraceSessionFacts? Session();

    /// <summary>A content hash of the routing table (rows + default): equal before and after = the table did not change.</summary>
    string PolicyFingerprint();

    IReadOnlyList<TraceTableRow> Table();

    IReadOnlyList<TraceGateway> Gateways();

    /// <summary>An A lookup through the session's own resolver (null when none runs).</summary>
    Task<DnsResolution?> ResolveSessionAsync(string host, CancellationToken ct);

    /// <summary>The OS resolver (every address family, in answer order).</summary>
    Task<IReadOnlyList<IPAddress>> ResolveSystemAsync(string host, CancellationToken ct);

    /// <summary>The machine's detected system DNS servers (for the <c>os</c> resolver's provenance).</summary>
    IReadOnlyList<string> SystemDnsServers();

    IReadOnlyList<string> ObservedDomains(IPAddress ip);

    /// <summary>The packet path's walk for <paramref name="ip"/> (null while idle).</summary>
    RouteExplanation? ExplainRoute(IPAddress ip);

    /// <summary>Why the OS sends <paramref name="ip"/> out this device before the tunnel, or null.</summary>
    string? KernelLocal(IPAddress ip);

    /// <summary>Arms the one-shot flow tap (null while idle; throws while another is armed).</summary>
    IFlowTap? ArmFlowTap(IPAddress ip, ushort port, TimeSpan ttl);
}

/// <summary>The production <see cref="IRouteTraceHost"/>: the running app's engine and routing settings.</summary>
internal sealed class AppRouteTraceHost(DesktopApp app) : IRouteTraceHost
{
    public const string DesktopOnly = "route trace is desktop-only";

    public string? Unsupported => app.Engine.Platform is IClientDiagnostics ? null : DesktopOnly;

    public TraceSessionFacts? Session()
    {
        var e = app.Engine;
        if (e.State != TunnelState.Connected)
        {
            return null;
        }

        var dns = e.DnsStatus;
        return new TraceSessionFacts(e.ExitNode, dns?.DnsMode ?? ClientDnsModes.System, dns?.DnsProviders ?? [],
            e.ActiveTransport ?? "udp", null, e.ConnectTarget, // #347: the frozen connect target — a mid-session save of the Default shifts neither the facts nor the prediction
            ObservationActive: dns?.ObservationActive ?? false, ObservationInertReason: dns?.ObservationInertReason,
            ObservationBefore: dns?.Recent); // read now, before any trace lookup can feed the map it is evidence about
    }

    public string PolicyFingerprint() => Fingerprint(app.Routing.Rules, app.Engine.ConnectTarget); // #347: the rows stay hot, but the default slot is the session's frozen one — a mid-session Default save must not shift the fingerprint

    public IReadOnlyList<TraceTableRow> Table() => [.. app.Routing.Rules.Select((r, i) => new TraceTableRow(i, r.IsEnabled, r.Kind, r.Match, r.Action, r.NodeId))];

    public IReadOnlyList<TraceGateway> Gateways()
    {
        var e = app.Engine;
        var advertised = e.AvailableGateways;
        var peers = e.Peers;
        var rows = advertised.Select(g =>
        {
            var peer = peers.FirstOrDefault(p => p.NodeIdHex == g.NodeIdHex);
            return new TraceGateway(g.NodeIdHex, g.Name.Length > 0 ? g.Name : peer?.Name ?? "", true, peer?.LastSeenUtc, true);
        }).ToList();
        rows.AddRange(peers.Where(p => p.Gateway && advertised.All(g => g.NodeIdHex != p.NodeIdHex))
            .Select(p => new TraceGateway(p.NodeIdHex, p.Name, false, p.LastSeenUtc, false)));
        return rows;
    }

    public Task<DnsResolution?> ResolveSessionAsync(string host, CancellationToken ct) => app.Engine.ResolveAsync(host, ct);

    public async Task<IReadOnlyList<IPAddress>> ResolveSystemAsync(string host, CancellationToken ct) =>
        await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

    public IReadOnlyList<string> SystemDnsServers()
    {
        // Spec #619 F6: name each detected server at its OWN port wherever the port is not the :53 default — the
        // OpenWrt `system` expansion's 127.0.0.1#5053/#5054 pair would otherwise render as two bare 127.0.0.1
        // entries (the doctor's doh-reachability label carries the port the same way). Naming only: the trace
        // never dials these, so the fact keeps its shape — a list of server texts.
        try { return [.. app.Engine.Platform.DetectSystemDns().Select(s => s.Port == DnsForwarderGrammar.DefaultPlainPort ? s.Address : $"{s.Address}:{s.Port}")]; }
        catch { return []; } // detection is best effort — the trace says "not detected"
    }

    public IReadOnlyList<string> ObservedDomains(IPAddress ip) => app.Engine.ObservedDomainsFor(ip);

    public RouteExplanation? ExplainRoute(IPAddress ip) => app.Engine.ExplainRoute(ip);

    public string? KernelLocal(IPAddress ip) => app.Engine.KernelLocalReason(ip);

    public IFlowTap? ArmFlowTap(IPAddress ip, ushort port, TimeSpan ttl) => app.Engine.ArmFlowTap(ip, port, ttl);

    /// <summary>The table's content identity: default + every row's index/enabled/kind/match/action/node, hashed — the same
    /// content <see cref="RoutePolicy"/>'s own no-op check compares (its fingerprint is private to the policy).</summary>
    internal static string Fingerprint(IReadOnlyList<RoutingSettings.RuleRecord> rows, string? @default)
    {
        var sb = new StringBuilder(@default ?? "auto");
        foreach (var r in rows)
        {
            sb.Append('\u0002').Append(r.Id).Append('\u0003').Append(r.IsEnabled ? 'e' : '-').Append('\u0003').Append(r.Kind)
              .Append('\u0003').Append(r.Match).Append('\u0003').Append(r.Action).Append('\u0003').Append(r.NodeId);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }
}
