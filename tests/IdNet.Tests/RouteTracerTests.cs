using System.IO;
using System.Net;
using IdNet.Client.App;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #300 (route trace), the tracer: for every way a trace can end — the destination answered through the predicted
/// node, a row gateway offline and the tail carrying it, the engine sending it elsewhere, a local carve, no answer, any HTTP
/// status, several A records, none, the forwarder's provenance, system DNS, a mesh name, a block row, a table edited mid-trace —
/// the trace's prediction, observation, hops and verdict say what really happened; and it refuses, never queues, what it cannot
/// run. Hermetic: the engine, the probe, the clock and the log ring are fakes — nothing here opens a socket.</summary>
public sealed class RouteTracerTests
{
    private static RouteTraceTarget Url(string raw)
    {
        Assert.True(RouteTraceTarget.TryParse(raw, out var t, out var err), err);
        return t;
    }

    private static async Task<RouteTrace> TraceAsync(TraceFakeHost host, TraceFakeProbe probe, string url = "https://example.com/", List<(string, string)>? progress = null)
    {
        var tracer = new RouteTracer(host, probe, host.Clock, () => host.Logs);
        var outcome = await tracer.RunAsync(Url(url), progress is null ? null : (s, st) => progress.Add((s, st)));
        Assert.Null(outcome.Refused);
        return outcome.Trace!;
    }

    // ---- ok / fallthrough / mismatch --------------------------------------------------------------------------------

    [Fact]
    public async Task A_Domain_Row_To_An_Online_Gateway_Predicts_And_Observes_That_Gateway()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe();

        var trace = await TraceAsync(host, probe);

        Assert.Equal(TracePrediction.LayerTunnel, trace.Predicted.Layer);
        Assert.Equal("gateway", trace.Predicted.Action);
        Assert.Equal("row", trace.Predicted.Source);
        Assert.Equal(0, trace.Predicted.RowIndex);
        Assert.Equal(TraceFakeHost.X, trace.Predicted.NodeId);
        Assert.Equal("frankfurt", trace.Predicted.NodeName);
        Assert.True(trace.Observed.SeenByEngine);
        Assert.Equal("peer", trace.Observed.Verdict);
        Assert.Equal(TraceFakeHost.X, trace.Observed.NodeId);
        Assert.Equal(200, trace.Probe.HttpStatus);
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Empty(trace.Verdict.Problems);
        Assert.True(trace.Dns.MappedBefore); // spec #312: the address was observed before the trace, so the ok is earned
        Assert.Equal(TraceFakeProbe.SourcePort, host.Tap!.BoundPort); // the probe's socket port keyed the tap before it connected
        Assert.True(host.Tap.Disposed);                               // the tap lives only for the trace
        Assert.Equal(["device", "dns", "layer", "rule", "exit", "destination"], trace.Hops.Select(h => h.Kind));
        Assert.All(trace.Hops, h => Assert.Equal("pass", h.Status));
    }

    [Fact]
    public async Task An_Offline_Row_Gateway_Falls_Through_To_The_Tail_And_The_Exit_Hop_Warns()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Explain = _ => new RouteExplanation("gateway", "anchor", null, TraceFakeHost.Y,
            [(0, $"gateway {TraceFakeHost.X}", "skipped — node offline (not advertising)"), (null, $"anchor {TraceFakeHost.Y}", $"gateway {TraceFakeHost.Y} chosen")]);
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.Y, 9, 7));

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Contains(trace.Predicted.Steps, s => s.RowIndex == 0 && s.Outcome.StartsWith("skipped — node offline", StringComparison.Ordinal));
        Assert.Equal("anchor", trace.Predicted.Source);
        Assert.Equal(TraceFakeHost.Y, trace.Predicted.NodeId);
        Assert.Equal(TraceFakeHost.Y, trace.Observed.NodeId);
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        var exit = Assert.Single(trace.Hops, h => h.Kind == "exit");
        Assert.Equal("warn", exit.Status);
        Assert.Equal("amsterdam", exit.Label);
        Assert.Contains("fallback amsterdam", exit.Detail);
    }

    [Fact]
    public async Task The_Engine_Sending_Elsewhere_Is_A_Problem_Naming_Both_Nodes_And_Sources()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.Y, 4, 3));

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
        var problem = Assert.Single(trace.Verdict.Problems);
        Assert.Contains("predicted frankfurt (row #1)", problem);
        Assert.Contains("engine sent via amsterdam (tail: anchor or first available)", problem);
        Assert.Equal("fail", trace.Hops.Single(h => h.Kind == "exit").Status);
    }

    // ---- spec #312: observation honesty ------------------------------------------------------------------------------

    [Fact]
    public async Task A_Domain_Row_With_Observation_Not_Proven_Is_A_Problem_Naming_Dns_Observation()
    {
        var host = TraceFakeHost.DomainRowToX(); // an enabled domain → gateway row to an online gateway
        host.Facts = host.Facts! with { ObservationActive = false, ObservationInertReason = "loopback redirect inert (self-test not seen)" };
        var progress = new List<(string, string)>();

        var trace = await TraceAsync(host, new TraceFakeProbe(), progress: progress);

        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
        var problem = Assert.Single(trace.Verdict.Problems);
        Assert.Contains("DNS observation", problem);
        Assert.Contains("loopback redirect inert (self-test not seen)", problem); // the layer that failed, from the live status
        Assert.DoesNotContain(RouteTracer.DomainRowsInert, problem);              // the mode wording is the OS-resolver step's, not the problem
        Assert.Equal("fail", progress.Last(p => p.Item1 == "route").Item2);
        Assert.Equal("warn", trace.Hops.Single(h => h.Kind == "rule").Status);
        Assert.Equal("warn", trace.Hops.Single(h => h.Kind == "exit").Status);
        Assert.Contains("DNS observation is not proven", trace.Hops.Single(h => h.Kind == "rule").Detail);
    }

    [Fact]
    public async Task A_Domain_Row_Matched_Only_By_The_Traces_Own_Lookup_Warns_The_Rule_And_Exit_Hops()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { ObservationBefore = [] }; // the address was never observed before this trace

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.False(trace.Dns.MappedBefore);
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status); // proven observation still earns the verdict; only the hops say how it matched
        var rule = trace.Hops.Single(h => h.Kind == "rule");
        var exit = trace.Hops.Single(h => h.Kind == "exit");
        Assert.Equal("warn", rule.Status);
        Assert.Contains(RouteTracer.MappingUnproven, rule.Detail);
        Assert.Equal("warn", exit.Status);
        Assert.Contains(RouteTracer.MappingUnproven, exit.Detail);
        Assert.Equal("pass", trace.Hops.Single(h => h.Kind == "layer").Status); // the flow itself was fine
    }

    [Fact]
    public async Task An_Observation_Older_Than_The_Map_Ttl_Is_Not_Evidence_Of_A_Map_Before_The_Trace()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with
        {
            ObservationBefore = [new IpDomainMap.Observation("www.example.com", "203.0.113.10",
                TraceFakeClock.Start.UtcDateTime.AddSeconds(-IpDomainMap.DefaultMaxTtlSeconds - 60))], // expired long before the trace
        };

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.False(trace.Dns.MappedBefore); // a mapping older than the TTL cap cannot still be steering, so it proves nothing
        Assert.Equal("warn", trace.Hops.Single(h => h.Kind == "rule").Status);
    }

    [Fact]
    public async Task Without_A_Domain_Row_Observation_Not_Being_Proven_Is_Not_A_Problem()
    {
        var host = TraceFakeHost.LocalIpRow();
        host.Facts = host.Facts! with { ObservationActive = false }; // an ip→local row never needs DNS observation

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Empty(trace.Verdict.Problems);
    }

    // ---- kernel layer -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Leading_Local_Row_Is_Kernel_Local_And_Ok_When_The_Engine_Never_Sees_The_Flow()
    {
        var host = TraceFakeHost.LocalIpRow();
        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal(TracePrediction.LayerKernelLocal, trace.Predicted.Layer);
        Assert.Equal("local", trace.Predicted.Action);
        Assert.False(trace.Observed.SeenByEngine);
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Equal("this device", trace.Hops.Single(h => h.Kind == "exit").Label);
    }

    [Fact]
    public async Task A_Local_Carve_The_Flow_Bypasses_Is_A_Problem()
    {
        var host = TraceFakeHost.LocalIpRow();
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.X, 3, 0));

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
        Assert.Contains(trace.Verdict.Problems, p => p.StartsWith(RouteTracer.LocalCarveMissing, StringComparison.Ordinal));
        Assert.Equal("fail", trace.Hops.Single(h => h.Kind == "layer").Status);
    }

    [Fact]
    public async Task A_Prefix_Carved_Destination_Rides_Its_Row_Without_A_False_Local_Carve_Mismatch()
    {
        // Issue #622 Q1: under the LOCAL base an ip→gateway row's CIDR rides the tunnel as a PREFIX rule — the
        // destination has no /32 of its own, yet the kernel hands it to the tunnel, so the engine's kernel-local
        // reason is null (LocalExitRouter.HasTunnelPrefixRoute — pinned engine-side in LocalExitRouterTestsKernelLocal)
        // and the trace predicts the row's gateway and the engine rides it: no false "local carve missing".
        var host = TraceFakeHost.DomainRowToX();
        host.Rows = [new(0, true, "ip", "203.0.113.0/24", "gateway", TraceFakeHost.X)];
        host.SessionDns = _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", false, [IPAddress.Parse("203.0.113.42")], null);
        host.Explain = _ => new RouteExplanation("gateway", "row", 0, TraceFakeHost.X, [(0, "ip 203.0.113.0/24", $"gateway {TraceFakeHost.X} chosen")]);
        host.Kernel = _ => null; // the fixed engine: the prefix rule carries the CIDR — the kernel hands it to the tunnel

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal(TracePrediction.LayerTunnel, trace.Predicted.Layer);
        Assert.Equal("gateway", trace.Predicted.Action);
        Assert.Equal(TraceFakeHost.X, trace.Predicted.NodeId);
        Assert.True(trace.Observed.SeenByEngine);
        Assert.Equal(TraceFakeHost.X, trace.Observed.NodeId);
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Empty(trace.Verdict.Problems);
        Assert.DoesNotContain(trace.Verdict.Problems, p => p.StartsWith(RouteTracer.LocalCarveMissing, StringComparison.Ordinal));
    }

    // ---- probe answers ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Destination_That_Never_Answers_Is_A_No_Answer_Problem()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Result = new TraceProbe(null, null, null, null, 10_000, "connect timed out after 10000 ms") };

        var trace = await TraceAsync(host, probe);

        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
        Assert.Contains("no answer: connect timed out after 10000 ms", trace.Verdict.Problems);
        Assert.Equal("fail", trace.Hops.Single(h => h.Kind == "destination").Status);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(503)]
    [InlineData(418)]
    public async Task Any_Http_Status_Is_An_Answer(int status)
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Result = new TraceProbe(10, 20, status, null, 40, null) };

        var trace = await TraceAsync(host, probe);

        Assert.Equal(status, trace.Probe.HttpStatus);
        Assert.DoesNotContain(trace.Verdict.Problems, p => p.StartsWith("no answer", StringComparison.Ordinal));
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
    }

    [Fact]
    public async Task A_Redirect_Is_An_Answer_Not_Followed_With_Its_Location_Reported()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Result = new TraceProbe(10, 20, 301, "https://www.example.com/", 40, null) };

        var trace = await TraceAsync(host, probe);

        Assert.Equal(301, trace.Probe.HttpStatus);
        Assert.Equal("https://www.example.com/", trace.Probe.Location);
        Assert.Equal(1, probe.Runs); // one request — the redirect is reported, not followed
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Contains("(not followed)", trace.Hops.Single(h => h.Kind == "destination").Detail);
    }

    // ---- DNS ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Of_Several_A_Records_The_First_Is_Probed_And_All_Are_Listed()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.SessionDns = _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", false,
            [IPAddress.Parse("203.0.113.10"), IPAddress.Parse("203.0.113.11"), IPAddress.Parse("203.0.113.12")], null);
        var probe = new TraceFakeProbe();

        var trace = await TraceAsync(host, probe);

        Assert.Equal(["203.0.113.10", "203.0.113.11", "203.0.113.12"], trace.Dns.Addresses);
        Assert.Equal("203.0.113.10", trace.Dns.ProbedAddress);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), probe.Address);   // the probe connects to the address the trace resolved
        Assert.Equal(IPAddress.Parse("203.0.113.10"), host.ArmedFor);   // …and the tap watches that very flow
        Assert.Equal(IPAddress.Parse("203.0.113.10"), host.ExplainedFor);
        Assert.Equal(["www.example.com"], trace.Dns.ObservedDomains);
    }

    [Fact]
    public async Task A_Host_With_No_A_Record_Is_A_Problem_And_Nothing_Is_Sent()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.SessionDns = _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", false, [], null); // NOERROR, AAAA only
        var probe = new TraceFakeProbe();

        var trace = await TraceAsync(host, probe);

        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
        Assert.Contains(RouteTracer.NoIpv4, trace.Verdict.Problems);
        Assert.Null(trace.Dns.ProbedAddress);
        Assert.Equal(0, probe.Runs);  // no connection attempted
        Assert.Null(host.ArmedFor);   // no tap armed
    }

    [Fact]
    public async Task An_Ipv6_Only_Os_Answer_Lists_The_Address_But_Probes_Nothing()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { DnsMode = "system" };
        host.SystemDns = _ => [IPAddress.Parse("2001:db8::10")];
        var probe = new TraceFakeProbe();

        var trace = await TraceAsync(host, probe);

        Assert.Equal(["2001:db8::10"], trace.Dns.Addresses);
        Assert.Contains(RouteTracer.NoIpv4, trace.Verdict.Problems);
        Assert.Equal(0, probe.Runs);
    }

    [Fact]
    public async Task A_Dns_Failure_Is_A_Problem()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.SessionDns = _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", false, [], "no such name (NXDOMAIN)");
        var probe = new TraceFakeProbe();

        var trace = await TraceAsync(host, probe);

        Assert.Contains("DNS failure: no such name (NXDOMAIN)", trace.Verdict.Problems);
        Assert.Equal(0, probe.Runs);
    }

    [Fact]
    public async Task Forwarding_Names_The_Answering_Entry_And_A_Repeat_Within_The_Ttl_Comes_From_Cache()
    {
        var host = TraceFakeHost.DomainRowToX();
        var lookups = 0;
        host.SessionDns = _ => new DnsResolution(DnsResolution.Forwarder, "https://dns.example/dns-query", ++lookups > 1,
            [IPAddress.Parse("203.0.113.10")], null);
        var tracer = new RouteTracer(host, new TraceFakeProbe(), host.Clock, () => []);

        var first = (await tracer.RunAsync(Url("https://example.com/"))).Trace!;
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.X, 1, 1));
        var second = (await tracer.RunAsync(Url("https://example.com/"))).Trace!;

        Assert.Equal("forwarder", first.Dns.Resolver);
        Assert.Equal("https://dns.example/dns-query", first.Dns.AnsweredBy);
        Assert.False(first.Dns.FromCache);
        Assert.True(second.Dns.FromCache);
        Assert.Same(second, tracer.Last); // only the last trace is kept
        Assert.Equal(0, host.SystemLookups);
    }

    [Fact]
    public async Task A_Zone_Only_Session_Resolver_Falls_Back_To_The_Os_Resolver()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.SessionDns = _ => new DnsResolution(DnsResolution.None, null, false, [], "this resolver answers *.idnet only");

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal("os", trace.Dns.Resolver);
        Assert.Equal(1, host.SystemLookups);
        Assert.Contains(trace.Predicted.Steps, s => s.Outcome == RouteTracer.DomainRowsInert);
    }

    [Fact]
    public async Task System_Mode_Resolves_Through_The_Os_And_States_Domain_Rows_Are_Inert()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { DnsMode = "system", DnsChain = [] };

        var trace = await TraceAsync(host, new TraceFakeProbe());

        Assert.Equal("os", trace.Dns.Resolver);
        Assert.Equal("system DNS 192.168.1.1", trace.Dns.AnsweredBy);
        Assert.Contains(trace.Predicted.Steps, s => s.What == "dns mode system" && s.Outcome == RouteTracer.DomainRowsInert);
        Assert.Equal(0, host.SessionLookups);
    }

    [Fact]
    public async Task A_Mesh_Name_Resolves_Through_The_Mesh_Directory_And_Takes_The_Mesh_Path()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { DnsMode = "system" }; // even in system mode the zone answers *.idnet
        var member = IPAddress.Parse("100.64.0.20");
        host.SessionDns = _ => new DnsResolution(DnsResolution.MeshDirectory, null, false, [member], null);
        host.Explain = _ => new RouteExplanation("mesh", "overlay", null, TraceFakeHost.Box, [(null, $"mesh member {TraceFakeHost.Box}", "the mesh path — sent to the member directly")]);
        host.Tap = new TraceFakeTap(new FlowTapResult("peer", TraceFakeHost.Box, 5, 5));

        var trace = await TraceAsync(host, new TraceFakeProbe(), "https://box.home.idnet/");

        Assert.Equal("mesh-directory", trace.Dns.Resolver);
        Assert.Equal(TracePrediction.LayerMesh, trace.Predicted.Layer);
        Assert.DoesNotContain(trace.Hops, h => h.Kind == "exit");
        Assert.Equal(TraceVerdict.Ok, trace.Verdict.Status);
        Assert.Equal(0, host.SystemLookups);
    }

    // ---- block --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Predicted_Block_The_Engine_Refuses_Is_Blocked_Not_A_Problem()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Explain = _ => new RouteExplanation("block", "row", 0, null, [(0, "block", "block → refused")]);
        host.Tap = new TraceFakeTap(new FlowTapResult("refused", null, 1, 1));
        var probe = new TraceFakeProbe { Result = new TraceProbe(null, null, null, null, 3, "connect failed: connection refused (RST)") };

        var trace = await TraceAsync(host, probe);

        Assert.Equal(TraceVerdict.Blocked, trace.Verdict.Status);
        Assert.Empty(trace.Verdict.Problems);
        Assert.Equal("skip", trace.Hops.Single(h => h.Kind == "destination").Status);
    }

    // ---- table changed / progress -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Table_Edited_During_The_Trace_Is_A_Problem_Named_As_Such()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { OnRun = () => host.Fingerprint = "edited" };

        var trace = await TraceAsync(host, probe);

        Assert.NotEqual(trace.Session.PolicyFingerprintBefore, trace.Session.PolicyFingerprintAfter);
        Assert.Contains(RouteTracer.TableChanged, trace.Verdict.Problems);
        Assert.Equal(TraceVerdict.Problem, trace.Verdict.Status);
    }

    [Fact]
    public async Task Progress_Reports_Every_Step_In_Order()
    {
        var progress = new List<(string, string)>();
        await TraceAsync(TraceFakeHost.DomainRowToX(), new TraceFakeProbe(), progress: progress);

        Assert.Equal(
            [("dns", "running"), ("dns", "pass"), ("route", "running"), ("route", "pass"), ("probe", "running"), ("probe", "pass"), ("verdict", "pass")],
            progress);
    }

    // ---- refusals -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Disconnected_Session_Is_Refused()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = null;
        var outcome = await new RouteTracer(host, new TraceFakeProbe()).RunAsync(Url("https://example.com/"));

        Assert.Null(outcome.Trace);
        Assert.Equal(RouteTracer.ConnectFirst, outcome.Refused);
    }

    [Fact]
    public async Task An_Exit_Node_Session_Is_Refused()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Facts = host.Facts! with { ExitNode = true };
        var probe = new TraceFakeProbe();
        var outcome = await new RouteTracer(host, probe).RunAsync(Url("https://example.com/"));

        Assert.Equal(RouteTracer.ExitNodeSession, outcome.Refused);
        Assert.Equal(0, probe.Runs);
    }

    [Fact]
    public async Task A_Host_Without_The_Desktop_Seam_Is_Refused()
    {
        var host = TraceFakeHost.DomainRowToX();
        host.Unsupported = AppRouteTraceHost.DesktopOnly;
        var outcome = await new RouteTracer(host, new TraceFakeProbe()).RunAsync(Url("https://example.com/"));

        Assert.Equal("route trace is desktop-only", outcome.Refused);
    }

    [Fact]
    public async Task A_Second_Trace_While_One_Runs_Is_Refused_And_The_First_Completes()
    {
        var host = TraceFakeHost.DomainRowToX();
        var probe = new TraceFakeProbe { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var tracer = new RouteTracer(host, probe, host.Clock, () => []);

        var first = tracer.RunAsync(Url("https://example.com/"));
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the first trace owns the flight and is probing
        var second = await tracer.RunAsync(Url("https://example.com/"));
        probe.Gate.SetResult();
        var done = await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RouteTracer.AlreadyRunning, second.Refused);
        Assert.NotNull(done.Trace);
        Assert.Same(done.Trace, tracer.Last);
    }

    // ---- the real HTTP probe, against a loopback listener -------------------------------------------------------------

    [Fact]
    public async Task The_Http_Probe_Binds_Its_Port_Before_Connecting_And_Reports_A_Redirect_Without_Following_It()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[4096];
            var request = "";
            while (!request.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(buf);
                if (n == 0)
                {
                    break;
                }

                request += System.Text.Encoding.ASCII.GetString(buf, 0, n);
            }

            await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: /next?s=1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            return (Request: request, Remote: ((IPEndPoint)client.Client.RemoteEndPoint!).Port);
        });
        ushort? bound = null;

        var result = await new HttpRouteTraceProbe().RunAsync(Url($"http://127.0.0.1:{port}/start?q=1"), IPAddress.Loopback, p => bound = p,
            TimeSpan.FromSeconds(10), CancellationToken.None);
        var (request, remote) = await served.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(result.Error);
        Assert.Equal(302, result.HttpStatus);
        Assert.Equal("/next?s=1", result.Location);
        Assert.NotNull(result.ConnectMs);
        Assert.Null(result.TlsMs);                          // plain http has no TLS phase
        Assert.StartsWith("GET /start?q=1 HTTP/1.1", request); // the URL as typed, query included
        Assert.Equal((ushort)remote, Assert.NotNull(bound)); // the tap's key is the socket's real source port
    }

    // ---- the URL ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://example.com", "https", "example.com", 443, "/")]
    [InlineData("http://Example.COM/a/b", "http", "example.com", 80, "/a/b")]
    [InlineData("https://example.com:8443/x?y=1", "https", "example.com", 8443, "/x")]
    [InlineData("http://203.0.113.5/", "http", "203.0.113.5", 80, "/")]
    public void A_Http_Url_Parses_With_Its_Default_Port(string raw, string scheme, string host, int port, string path)
    {
        var t = Url(raw);
        Assert.Equal((scheme, host, port, path), (t.Scheme, t.Host, t.Port, t.Path));
    }

    [Theory]
    [InlineData(null, RouteTraceTarget.ErrEnterUrl)]
    [InlineData("", RouteTraceTarget.ErrEnterUrl)]
    [InlineData("example.com", RouteTraceTarget.ErrEnterUrl)]
    [InlineData("ftp://example.com/", RouteTraceTarget.ErrEnterUrl)]
    [InlineData("file:///etc/passwd", RouteTraceTarget.ErrEnterUrl)]
    [InlineData("https://user:pass@example.com/", RouteTraceTarget.ErrUserInfo)]
    [InlineData("http://[2001:db8::1]/", RouteTraceTarget.ErrIpv6)]
    public void Anything_But_A_Plain_Http_Url_Is_Refused(string? raw, string error)
    {
        Assert.False(RouteTraceTarget.TryParse(raw, out _, out var why));
        Assert.Equal(error, why);
    }

    [Fact]
    public void The_Display_Form_Elides_Query_Values()
    {
        var t = Url("https://example.com/search?q=secret-term&token=abc123#frag");
        Assert.Equal("https://example.com:443/search?q=…&token=…", t.Display);
        Assert.Equal("?q=secret-term&token=abc123", t.Query); // the probe still requests the URL as typed
    }

    [Fact]
    public void A_Bare_Query_Token_Is_Elided_In_The_Display_Form()
    {
        var t = Url("https://example.com/dl?AbCdEf123&v=2");
        Assert.Equal("https://example.com:443/dl?…&v=…", t.Display);
        Assert.Equal("?AbCdEf123&v=2", t.Query);
    }

    // ---- the production trace host's system-DNS naming -------------------------------------------------------------------

    [Fact]
    public void The_Trace_Host_Names_A_Detected_Server_At_Its_Own_Port_When_It_Is_Not_The_Default()
    {
        // Spec #619 F6: the OpenWrt `system` expansion returns the operator's dnsmasq upstreams — 127.0.0.1#5053 and
        // #5054 among them — so the trace's system-DNS fact must carry each entry's own port (the port-carrying label
        // the doctor's doh-reachability uses), not flatten the pair into two bare, indistinguishable 127.0.0.1 entries.
        // A :53 server stays bare. Naming only — the trace never dials these.
        var dir = TestTempDir.Create("route-trace-host");
        var app = TestClientApp.Create(Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"),
            Path.Combine(dir, "routing.json"), new ScriptedSystemDnsPlatform(), Path.Combine(dir, "update-settings.json"),
            Path.Combine(dir, "connection-state.json"), manifestFetcher: _ => Task.FromResult<string?>(null));
        try
        {
            Assert.Equal(["127.0.0.1:5053", "127.0.0.1:5054", "192.168.1.1"], new AppRouteTraceHost(app).SystemDnsServers());
        }
        finally
        {
            app.Engine.Shutdown();
            app.Dispose();
        }
    }

    /// <summary>A platform whose system-DNS detection is scripted — the trace host's naming test only; no session ever
    /// runs on it, so every kernel-facing member refuses by throwing.</summary>
    private sealed class ScriptedSystemDnsPlatform : IClientPlatform
    {
        public IReadOnlyList<SystemDnsServer> Servers { get; } =
        [
            new("127.0.0.1", "dnsmasq upstream", 5053), // the OpenWrt pair: https-dns-proxy's own ports
            new("127.0.0.1", "dnsmasq upstream", 5054),
            new("192.168.1.1", "wan"),                  // a plain :53 server — named bare
        ];

        public string Name => "scripted";
        public ITun CreateTun() => throw new NotSupportedException("no session in this test");
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new NotSupportedException("no session in this test");
        public void SetupFullTunnel(TunnelRouting routing) => throw new NotSupportedException("no session in this test");
        public void TeardownFullTunnel(TunnelRouting routing) => throw new NotSupportedException("no session in this test");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException("no session in this test");
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException("no session in this test");
        public void TeardownDnsRedirect() { } // nothing was ever installed
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null); // present for the interface — this test never installs anything

        // The per-destination machinery is out of scope here — refuse by name so no session could ever ride it.
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new NotSupportedException("no session in this test");
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException("no session in this test");
        public void RemoveGlobalTunnelDefault() => throw new NotSupportedException("no session in this test");
        public void AddDirectRoute(IPAddress destination) => throw new NotSupportedException("no session in this test");
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException("no session in this test");
        public void RemoveDirectRoute(IPAddress destination) => throw new NotSupportedException("no session in this test");
        public void RemoveTunnelRoute(IPAddress destination) => throw new NotSupportedException("no session in this test");
        public void AddTunnelPrefixRoute(string cidr) => throw new NotSupportedException("no session in this test");
        public void RemoveTunnelPrefixRoute(string cidr) => throw new NotSupportedException("no session in this test");
        public void CleanupRouting() { } // nothing was ever installed

        public IReadOnlyList<SystemDnsServer> DetectSystemDns() => Servers;
    }
}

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
