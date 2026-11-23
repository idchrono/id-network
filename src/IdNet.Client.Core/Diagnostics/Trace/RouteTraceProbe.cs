using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace IdNet.Client.Diagnostics.Trace;

/// <summary>The active probe of a route trace (spec #300 decision 1) — a seam so the tracer stays hermetic in tests.</summary>
public interface IRouteTraceProbe
{
    /// <summary>Requests <paramref name="target"/> from <paramref name="address"/> (the address the trace itself resolved),
    /// reporting the local port of its socket through <paramref name="bindSourcePort"/> BEFORE the first packet leaves —
    /// the flow tap's third key. Never throws for a destination that does not answer: the error is in the result.</summary>
    Task<TraceProbe> RunAsync(RouteTraceTarget target, IPAddress address, Action<ushort> bindSourcePort, TimeSpan budget, CancellationToken ct);
}

/// <summary>The production probe: a <see cref="SocketsHttpHandler"/> whose <c>ConnectCallback</c> connects an ordinary,
/// unmarked IPv4 socket to the resolved address (so it rides the TUN like user traffic — the <c>GatewayEgressCheck</c>
/// precedent) after binding it and handing its local port to the tap. One <c>GET</c>, response headers only, redirects not
/// followed (<c>Location</c> reported), no proxy, no cookies, the whole exchange bounded by the budget. Any HTTP status is an
/// answer; a connect / TLS / HTTP timeout or error is not, and names its phase.</summary>
public sealed class HttpRouteTraceProbe : IRouteTraceProbe
{
    public async Task<TraceProbe> RunAsync(RouteTraceTarget target, IPAddress address, Action<ushort> bindSourcePort, TimeSpan budget, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var https = target.Scheme == Uri.UriSchemeHttps;
        int? connectMs = null;
        int? tlsMs = null;
        long connectedAt = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                    bindSourcePort((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);
                    var start = clock.ElapsedMilliseconds;
                    await socket.ConnectAsync(new IPEndPoint(address, target.Port), token).ConfigureAwait(false);
                    connectedAt = clock.ElapsedMilliseconds;
                    connectMs = (int)(connectedAt - start);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            // Called once the connection is ready for HTTP: after the TLS handshake on https — the TLS timing's end mark.
            PlaintextStreamFilter = (ctx, _) =>
            {
                if (https)
                {
                    tlsMs = (int)(clock.ElapsedMilliseconds - connectedAt);
                }

                return ValueTask.FromResult(ctx.PlaintextStream);
            },
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var uri = new Uri($"{target.Scheme}://{target.Host}:{target.Port.ToString(CultureInfo.InvariantCulture)}{target.Path}{target.Query}"); // the parsed (already escaped) parts, verbatim
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("idnet-route-trace/1");
        request.Headers.Accept.ParseAdd("*/*");

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return new TraceProbe(connectMs, tlsMs, (int)response.StatusCode, response.Headers.Location?.OriginalString,
                (int)clock.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var ms = clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
            var why = connectMs is null ? $"connect timed out after {ms} ms"
                : https && tlsMs is null ? $"TLS handshake timed out after {ms} ms"
                : $"no HTTP response within {ms} ms";
            return new TraceProbe(connectMs, tlsMs, null, null, (int)clock.ElapsedMilliseconds, why);
        }
        catch (HttpRequestException e)
        {
            return new TraceProbe(connectMs, tlsMs, null, null, (int)clock.ElapsedMilliseconds, Describe(e, connectMs is not null));
        }
    }

    /// <summary>The phase and cause of a failed exchange, in words.</summary>
    private static string Describe(HttpRequestException e, bool connected)
    {
        for (Exception? inner = e; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case SocketException se when !connected:
                    return $"connect failed: {Words(se.SocketErrorCode)}";
                case AuthenticationException ae:
                    return $"TLS failed: {ae.Message}";
            }
        }

        return $"HTTP failed: {e.Message}";
    }

    private static string Words(SocketError code) => code switch
    {
        SocketError.ConnectionRefused => "connection refused (RST)",
        SocketError.ConnectionReset => "connection reset",
        SocketError.HostUnreachable => "host unreachable",
        SocketError.NetworkUnreachable => "network unreachable",
        SocketError.TimedOut => "timed out",
        SocketError.AccessDenied => "access denied",
        _ => code.ToString(),
    };
}
