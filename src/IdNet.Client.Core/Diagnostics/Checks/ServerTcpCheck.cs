using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using IdNet.Client.Platform;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Server layer gate (plan diagnostics-doctor-page check #1): raw TCP reachability of the profile's server control
/// address, plus a TLS handshake when the endpoint is https — nothing above this layer means anything while the server itself
/// cannot be dialled. The probe goes through <see cref="DiagContext.TcpProbe"/> so tests fake it and production rides a real
/// dual-mode socket; locally originated probe traffic takes exactly the routing under diagnosis, which is why a failure hint
/// must distinguish DNS/refused/firewall/TLS causes rather than just saying "unreachable" (FM2's self-DoS shows up here as a
/// timeout once the client's own tunnel swallows its control traffic).</summary>
public sealed class ServerTcpCheck : IDiagCheck
{
    public string Id => "server-tcp";

    public DiagLayer Layer => DiagLayer.Server;

    public string Title => "Server control port reachable";

    public bool Gate => true; // every higher layer talks through this connection or not at all

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var endpoint = ctx.ServerEndpoint;
        if (endpoint is null || endpoint.Host.Length == 0)
        {
            return Result(DiagStatus.Skip, "no profile server endpoint configured", null);
        }

        var tls = endpoint.Scheme is "https" or "wss";
        var target = $"{endpoint.Host}:{endpoint.Port} ({(tls ? "tcp+tls" : "tcp")})";
        var probe = ctx.TcpProbe ?? DefaultProbeAsync;
        try
        {
            var latencyMs = await probe(endpoint.Host, endpoint.Port, tls, ct).ConfigureAwait(false);
            return Result(DiagStatus.Pass, $"{target} answered in {latencyMs:F0} ms", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
        }
        catch (Exception e)
        {
            var uplink = (ctx.Platform as IClientDiagnostics)?.HasDefaultRoute(); // #177: the fact that separates a dead network from FM2
            return Result(DiagStatus.Fail, $"{target} unreachable: {e.Message}", HintFor(e, uplink));
        }
    }

    /// <summary>Production probe: connect a dual-mode socket and (for https endpoints) complete one TLS handshake. The cert is
    /// accepted unconditionally on purpose — this probe diagnoses reachability of the port, not identity (the control protocol
    /// authenticates with its own crypto), so a self-signed server must report Pass here, not Fail.</summary>
    private static async Task<double> DefaultProbeAsync(string host, int port, bool tls, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true };
        await socket.ConnectAsync(host, port, ct).ConfigureAwait(false);
        if (tls)
        {
            using var ssl = new SslStream(new NetworkStream(socket, false), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct).ConfigureAwait(false);
        }

        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    /// <summary>Turns the connect failure into the workflow's "what to do next" line (plan table #1): name resolution problems
    /// point at the profile hostname / local DNS, refusals and timeouts at firewalls — including the client's own tunnel rules
    /// (FM2) when a previously working connection stopped answering after full-tunnel routing went in. <paramref name="uplink"/>
    /// (plan #177) refines unreachable verdicts: a machine with NO default route has a dead uplink, not a swallowed one —
    /// claiming FM2 there would send the operator after the tunnel while the network cable is what is unplugged.</summary>
    private static string HintFor(Exception e, bool? uplink) => e switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData } se
            => $"server hostname could not be resolved ({se.Message}) — check the profile's server address and this machine's DNS",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused }
            => "connection refused — is the server process up and listening on that port? A firewall REJECT looks like this too",
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable } when uplink == false
            => "this machine has no default route — the uplink is down and nothing can leave this host; reconnect once the network is back (not FM2: the tunnel cannot swallow a route that does not exist)",
        SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.NetworkUnreachable or SocketError.HostUnreachable }
            => "no route to the server — check local connectivity and any firewall dropping the control port; if it worked before full-tunnel was enabled, see FM2 (self-DoS: the tunnel swallowing its own control traffic)",
        AuthenticationException => "TCP reached the port but the TLS handshake failed — a TLS-intercepting firewall or a non-TLS listener is in the way",
        _ => "firewall or network path blocking the control port?",
    };

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
