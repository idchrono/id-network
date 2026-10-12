using System.Net;
using IdNet.Core.Dns;
using IdNet.Core.Protocol; // MeshPeer (the directory view the zone is answered from) + DohStats

namespace IdNet.Client.Tunnel;

/// <summary>The exit node's mesh DNS service (plan gateway-doh-dns): a resolver bound to the session's overlay IP on
/// port 53, answering <c>*.idnet</c> from this node's live directory view and forwarding foreign names over DoH out its
/// physical NIC — so full-tunnel clients' :53 traffic (steered here by the core routing rule) is encrypted end-to-end:
/// Noise inside the mesh, TLS to the provider. The Engine starts it after registration for an exit-node session with DNS
/// enabled and stops it on teardown; while it listens, the MeshNode advertises the Dns capability in its Register frame.
/// A bind failure (port 53 needs root/CAP_NET_BIND_SERVICE) throws — the caller degrades per plan decision 4.</summary>
public sealed class GatewayDns : IAsyncDisposable
{
    private readonly string _providerUrl;
    private readonly Func<IReadOnlyList<MeshPeer>> _peers; // this node's live directory view (the zone source)
    private readonly string _networkId;
    private readonly int _port;
    private readonly Action<string>? _diag;

    /// <summary>Test seam: builds the DoH client per bind instead of the production one — lets tests inject a scripted
    /// handler so no real provider is ever contacted. Null in product code.</summary>
    private readonly Func<string, Action<string>?, DohClient>? _dohFactory;

    /// <summary>The node's own registration identity (plan resolver-self-name-nxdomain), read LIVE on every query — the peer list never contains this node, so without it its OWN name is an NXDOMAIN here too. Null = peers only: existing callers stay byte-identical.</summary>
    private readonly Func<(string Name, IPAddress? OverlayIp)?>? _self;

    private DnsServer? _server;   // built per bind: the overlay IP can be reassigned mid-session, which re-binds it
    private IPAddress? _bind;     // where the current listener sits (null when stopped)

    /// <param name="providerUrl">The DoH provider endpoint foreign names are forwarded to.</param>
    /// <param name="peers">This node's live peer directory — the zone (<c>&lt;device&gt;.&lt;network&gt;.idnet</c>) it answers from.</param>
    /// <param name="networkId">The joined network (the zone suffix).</param>
    /// <param name="self">(plan resolver-self-name-nxdomain) The node's own registration identity, read live on every query so an overlay-IP reassignment is reflected without a rebuild; null = peers only.</param>
    public GatewayDns(string providerUrl, Func<IReadOnlyList<MeshPeer>> peers, string networkId, Action<string>? diag = null,
        Func<(string Name, IPAddress? OverlayIp)?>? self = null)
        : this(providerUrl, peers, networkId, port: 53, diag, dohFactory: null, self) { }

    /// <summary>Test seam: an alternate bind port so the suite can exercise a real listener without root (port 53), and
    /// optionally a scripted DoH client factory instead of a live provider, plus the optional own-name self-provider.</summary>
    internal GatewayDns(string providerUrl, Func<IReadOnlyList<MeshPeer>> peers, string networkId, int port, Action<string>? diag = null,
        Func<string, Action<string>?, DohClient>? dohFactory = null, Func<(string Name, IPAddress? OverlayIp)?>? self = null)
    {
        if (string.IsNullOrWhiteSpace(providerUrl))
        {
            throw new ArgumentException("DoH provider url is empty", nameof(providerUrl));
        }

        _providerUrl = providerUrl;
        _peers = peers ?? throw new ArgumentNullException(nameof(peers));
        _networkId = networkId;
        _port = port;
        _diag = diag;
        _dohFactory = dohFactory;
        _self = self; // plan resolver-self-name-nxdomain: optional live provider of (own registration name, own overlay IP — null until registered)
    }

    /// <summary>The configured DoH provider endpoint (shown in the UI status block).</summary>
    public string ProviderUrl => _providerUrl;

    /// <summary>The address this listener is bound to (null when stopped) — clients steer :53 here.</summary>
    public IPAddress? BindAddress { get { lock (_gate) { return _bind; } } }

    /// <summary>The port the current listener answers on (the configured one; 0 when stopped).</summary>
    public int Port => Volatile.Read(ref _portLive);
    private volatile int _portLive;

    /// <summary>True while a listener is bound and answering.</summary>
    public bool Running { get { lock (_gate) { return _server is not null; } } }

    /// <summary>The resolver's query counters (queries / zone answers / DoH forwards / failures).</summary>
    public (long Queries, long AnsweredLocal, long Forwarded, long Failed)? Counters
    {
        get
        {
            lock (_gate)
            {
                return _server?.Counters;
            }
        }
    }

    /// <summary>The provider's error-only stats (null when stopped or never started — DnsServer disposes its client).</summary>
    public DohStats? DoH
    {
        get
        {
            lock (_gate)
            {
                return _doh?.Stats;
            }
        }
    }

    private readonly object _gate = new();
    private DohClient? _doh; // owned by the inner DnsServer (it disposes it); kept here for stats + error surfacing

    /// <summary>Binds and starts answering on <paramref name="bind"/>:<see cref="_port"/>. Throws when the bind fails —
    /// port busy or no permission to take 53; the caller decides how to degrade.</summary>
    public void Start(IPAddress bind)
    {
        lock (_gate)
        {
            StopLocked(); // a re-bind (overlay-IP reassignment) replaces whatever listener is up

            Action<string>? diag = _diag is { } d ? (Action<string>)(m => d($"[gateway-dns] {m}")) : null;
            // Plain egress: the exit node never full-tunnels itself, so no socket mark or platform protect seam — its DoH
            // goes straight out the physical NIC (plan decision 5). The provider hostname resolves via this host's own DNS.
            // Plain egress in production (the exit node never full-tunnels itself — plan decision 5); tests inject a scripted client.
            var doh = _dohFactory is { } f ? f(_providerUrl, diag) : new DohClient(_providerUrl, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: false, diag);
            try
            {
                // plan resolver-self-name-nxdomain: the zone also answers this node's OWN name (the peer list never contains self) — read live from _self, so an overlay-IP reassignment needs no rebuild; null before registration = NXDOMAIN, as today.
                var server = new DnsServer(new MeshDeviceDirectory(_peers, _networkId, _self), port: _port, diag,
                    forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: bind); // binds in the ctor — a failure throws here
                server.Start();

                _doh = doh;   // ownership passes to the DnsServer (it disposes it) only once we are live
                _server = server;
                _bind = bind;
                _portLive = server.Port;
            }
            catch { try { doh.Dispose(); } catch { /* best effort */ } throw; } // a failed bind must not leak the client
        }
    }

    /// <summary>Stops answering and releases the port (idempotent). The DoH client goes with its DnsServer.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (_server is { } s)
        {
            try { s.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort — the port may already be gone */ }
            _server = null;
        }
        _doh = null; // disposed by the DnsServer above (or never created)
        _bind = null;
        _portLive = 0;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            StopLocked();
        }

        await Task.CompletedTask;
    }
}
