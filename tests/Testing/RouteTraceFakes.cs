using System.Net;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;

namespace IdNet.Tests;

// ---- shared fakes (also used by RouteTraceReportTests, RouteTraceApiTests and the API goldens) ------------------------

/// <summary>A deterministic clock: fixed start, advanced only by the test.</summary>
internal sealed class TraceFakeClock : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
    private DateTimeOffset _now = Start;

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _now.UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A flow tap with a scripted result: what the engine "did" with the probe's flow.</summary>
internal sealed class TraceFakeTap(FlowTapResult? result) : IFlowTap
{
    public ushort? BoundPort { get; private set; }

    public bool Disposed { get; private set; }

    public FlowTapResult? Result { get; } = result;

    public void BindSourcePort(ushort port) => BoundPort = port;

    public void Dispose() => Disposed = true;
}

/// <summary>A probe with a scripted answer: binds a fixed source port, runs the test's hook, optionally waits on a gate,
/// advances the clock by its total time and answers <see cref="Result"/>.</summary>
internal sealed class TraceFakeProbe : IRouteTraceProbe
{
    public const ushort SourcePort = 41234;

    public TraceProbe Result { get; init; } = new(12, 30, 200, null, 80, null);
    public Action? OnRun { get; init; }
    public TaskCompletionSource? Gate { get; init; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TraceFakeClock? Clock { get; set; }
    public int Runs { get; private set; }
    public IPAddress? Address { get; private set; }

    public async Task<TraceProbe> RunAsync(RouteTraceTarget target, IPAddress address, Action<ushort> bindSourcePort, TimeSpan budget, CancellationToken ct)
    {
        Runs++;
        Address = address;
        bindSourcePort(SourcePort);
        OnRun?.Invoke();
        Entered.TrySetResult();
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Clock?.Advance(TimeSpan.FromMilliseconds(Result.TotalMs));
        return Result;
    }
}

/// <summary>The engine seam with scripted answers. <see cref="DomainRowToX"/>: a connected dns-forwarding session, row 0 =
/// domain example.com → gateway X (frankfurt, online), Y (amsterdam) also advertised; example.com resolves to 203.0.113.10
/// and the engine sends the flow to X.</summary>
internal sealed class TraceFakeHost : IRouteTraceHost
{
    public const string X = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string Y = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string Box = "cccccccccccccccccccccccccccccccc";

    public TraceFakeClock Clock { get; } = new();
    public string? Unsupported { get; set; }
    public TraceSessionFacts? Facts { get; set; } = new(false, "dns-forwarding", ["https://dns.example/dns-query"], "udp", null, null,
        ObservationActive: true,
        // spec #312: the default host observed this address BEFORE the trace, so a matched domain row is earned, not self-made
        ObservationBefore: [new IpDomainMap.Observation("www.example.com", "203.0.113.10", TraceFakeClock.Start.UtcDateTime.AddSeconds(-30))]);
    public List<TraceTableRow> Rows { get; set; } = [new(0, true, "domain", @"example\.com$", "gateway", X)];
    public List<TraceGateway> GatewayList { get; set; } =
    [
        new(X, "frankfurt", true, TraceFakeClock.Start.UtcDateTime.AddSeconds(-5), true),
        new(Y, "amsterdam", true, TraceFakeClock.Start.UtcDateTime.AddSeconds(-3), true),
    ];
    public Func<string, DnsResolution?> SessionDns { get; set; } =
        _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", false, [IPAddress.Parse("203.0.113.10")], null);
    public Func<string, IReadOnlyList<IPAddress>> SystemDns { get; set; } = _ => [IPAddress.Parse("203.0.113.10")];
    public Func<IPAddress, RouteExplanation?> Explain { get; set; } =
        _ => new RouteExplanation("gateway", "row", 0, X, [(0, $"gateway {X}", $"gateway {X} chosen")]);
    public Func<IPAddress, string?> Kernel { get; set; } = _ => null;
    public TraceFakeTap? Tap { get; set; } = new(new FlowTapResult("peer", X, 12, 10));
    public string Fingerprint { get; set; } = "0123456789abcdef";
    public List<LogEntry> Logs { get; } = [];

    public int SessionLookups { get; private set; }
    public int SystemLookups { get; private set; }
    public IPAddress? ArmedFor { get; private set; }
    public IPAddress? ExplainedFor { get; private set; }

    public static TraceFakeHost DomainRowToX() => new();

    /// <summary>Row 0 = ip 203.0.113.0/24 → local (a leading local row the OS carves out); the engine never sees the flow.</summary>
    public static TraceFakeHost LocalIpRow() => new()
    {
        Rows = [new(0, true, "ip", "203.0.113.0/24", "local", null)],
        Explain = _ => new RouteExplanation("local", "row", 0, null, [(0, "local", "local — decided below the tunnel")]),
        Kernel = _ => "inside 203.0.113.0/24 — a leading local row, carved out of the tunnel by the OS",
        Tap = new TraceFakeTap(null),
    };

    public TraceSessionFacts? Session() => Facts;

    public string PolicyFingerprint() => Fingerprint;

    public IReadOnlyList<TraceTableRow> Table() => Rows;

    public IReadOnlyList<TraceGateway> Gateways() => GatewayList;

    public Task<DnsResolution?> ResolveSessionAsync(string host, CancellationToken ct)
    {
        SessionLookups++;
        return Task.FromResult(SessionDns(host));
    }

    public Task<IReadOnlyList<IPAddress>> ResolveSystemAsync(string host, CancellationToken ct)
    {
        SystemLookups++;
        return Task.FromResult(SystemDns(host));
    }

    public IReadOnlyList<string> SystemDnsServers() => ["192.168.1.1"];

    public IReadOnlyList<string> ObservedDomains(IPAddress ip) => ip.Equals(IPAddress.Parse("203.0.113.10")) ? ["www.example.com"] : [];

    public RouteExplanation? ExplainRoute(IPAddress ip)
    {
        ExplainedFor = ip;
        return Explain(ip);
    }

    public string? KernelLocal(IPAddress ip) => Kernel(ip);

    public IFlowTap? ArmFlowTap(IPAddress ip, ushort port, TimeSpan ttl)
    {
        ArmedFor = ip;
        return Tap;
    }
}
