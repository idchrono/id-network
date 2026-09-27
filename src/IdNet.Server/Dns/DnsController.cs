using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;

namespace IdNet.Server.Dns;

/// <summary>Query counters for the admin status block (plan server-controlled-dns). Named fields on purpose: a
/// bare ValueTuple serializes to <c>{}</c> (its Item1..N are fields, and System.Text.Json only writes properties).</summary>
public sealed record QueryCounters(long Queries, long AnsweredLocal, long Forwarded, long Failed)
{
    public static readonly QueryCounters None = new(0, 0, 0, 0);
}

/// <summary>Runtime owner of the server's DNS listener (plan server-controlled-dns): (re)builds the
/// <see cref="DnsServer"/> — with its server-side <see cref="DohClient"/> when enabled — from a
/// <see cref="DnsSettings"/> so the web UI can toggle / rebind it without a restart. The two capabilities are
/// injected separately (ISP): <paramref name="registry"/> supplies the live gateway lookup for the served endpoint,
/// <paramref name="directory"/> answers *.idnet names — in production both are the coordination server itself (the
/// built-in gateway is a member of the default network). The listener is a best-effort feature: a bind failure
/// (port in use, not root) is reported through <see cref="LastError"/> — the server keeps serving the mesh, just
/// without DNS.</summary>
public sealed class DnsController : IAsyncDisposable
{
    private readonly INetworkRegistry _registry;
    private readonly IDeviceDirectory _directory;
    private readonly Action<string>? _diag;
    private readonly object _gate = new();

    private DnsServer? _server;
    private DohClient? _doh; // kept for the stats block; DnsServer.DisposeAsync disposes it (idempotent)
    private string? _lastError;

    public DnsController(INetworkRegistry registry, IDeviceDirectory directory, Action<string>? diag = null)
    {
        _registry = registry;
        _directory = directory;
        _diag = diag;
    }

    /// <summary>Whether the listener is currently bound.</summary>
    public bool Running { get { lock (_gate) return _server is not null; } }

    /// <summary>The bound UDP port (null while not running — the actual value, which matters for port 0 in tests).</summary>
    public int? Port { get { lock (_gate) return _server?.Port; } }

    /// <summary>The last bind/apply error for the web UI (null after a success).</summary>
    public string? LastError { get { lock (_gate) return _lastError; } }

    /// <summary>Query counters of the live listener (zeros while not running).</summary>
    public QueryCounters Counters
    {
        get
        {
            lock (_gate)
            {
                if (_server is null) return QueryCounters.None;
                var (q, a, f, fa) = _server.Counters;
                return new QueryCounters(q, a, f, fa);
            }
        }
    }

    /// <summary>The DoH client's error-only stats (null when not running or when DoH is off).</summary>
    public DohStats? Doh { get { lock (_gate) return _doh?.Stats; } }

    /// <summary>The DNS endpoint served to members under <paramref name="settings"/>, or null: DNS must be enabled,
    /// the listener must be bound, and a gateway must be registered — the endpoint is its overlay IP (the built-in
    /// exit node joins the default network only, so that is the only network served for now).</summary>
    public DnsEndpoint? EndpointFor(DnsSettings settings)
    {
        if (!settings.Enabled) return null;
        var port = Port;
        if (port is null) return null;
        var gw = _registry.GetDevices(NetworkInfo.DefaultNetworkId).FirstOrDefault(d => d.Gateway && d.Online);
        return gw is null ? null : new DnsEndpoint(gw.OverlayIp, port.Value);
    }

    /// <summary>Stops the current listener (if any) and starts a fresh one for <paramref name="settings"/>
    /// (disabled settings stop it entirely). Returns null on success, the bind error message on failure — in the
    /// failure case the listener stays down and the settings are left to the caller to persist or not.</summary>
    public string? Apply(DnsSettings settings)
    {
        lock (_gate)
        {
            StopLocked();
            _lastError = null;
            if (!settings.Enabled) return null;

            DohClient? doh = null;
            try
            {
                var upstream = ParsePlainUpstream(settings.PlainUpstream);
                if (settings.UseDoh)
                {
                    // Server-side DoH: the VPS queries the provider with its own clean egress (no socket mark —
                    // the mark is a client-side tunnel-escape mechanism and means nothing here). The plain upstream,
                    // when given, is the DnsServer's fallback after DoH fails.
                    doh = new DohClient(settings.DohUrl, TimeSpan.FromSeconds(5), retries: 2, useSocketMark: false, _diag);
                    _server = new DnsServer(_directory, settings.Port, _diag,
                        upstreams: upstream is { } up ? [up] : null,
                        forwardMode: DnsServer.ForwardMode.Doh, doh: doh);
                }
                else
                {
                    _server = new DnsServer(_directory, settings.Port, _diag,
                        upstreams: upstream is { } up ? [up] : null,
                        forwardMode: DnsServer.ForwardMode.Direct);
                }
                _doh = doh;
                _server.Start();
                _diag?.Invoke($"dns: listening on udp :{_server.Port}  zone '{DnsServer.Zone}.'  " +
                    (settings.UseDoh ? $"doh={settings.DohUrl}" : "no doh") +
                    (upstream is { } u ? $"  plain-upstream={u}" : "  foreign names -> REFUSED"));
                return null;
            }
            catch (Exception ex)
            {
                doh?.Dispose();
                if (_server is { } s) { try { s.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } }
                _server = null; _doh = null;
                _lastError = $"cannot bind udp :{settings.Port}: {ex.Message} (pick a different port in the web ui)";
                return _lastError;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        DnsServer? s;
        lock (_gate) { s = _server; _server = null; _doh = null; } // the DnsServer disposes its DohClient itself
        if (s is not null) { try { await s.DisposeAsync(); } catch { /* already gone */ } }
    }

    private void StopLocked()
    {
        if (_server is { } s)
        {
            try { s.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort — a stop failure must not block a rebind */ }
            _server = null;
        }
        _doh = null; // DnsServer.DisposeAsync disposed it (idempotent)
    }

    /// <summary>"ip" or "ip:port" (port defaults to 53) → upstream endpoint; null/empty = no plain upstream.
    /// Throws ArgumentException on a non-IPv4 value — the web API validates before it gets here, this is the
    /// second line of defense for hand-edited dns.json files.</summary>
    internal static IPEndPoint? ParsePlainUpstream(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        var host = t;
        var port = 53;
        var colon = t.LastIndexOf(':');
        if (colon > 0 && int.TryParse(t[(colon + 1)..], out var p) && p is > 0 and <= 65535)
        {
            host = t[..colon];
            port = p;
        }
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException($"plain upstream '{s}' is not an IPv4 address");
        return new IPEndPoint(ip, port);
    }
}
