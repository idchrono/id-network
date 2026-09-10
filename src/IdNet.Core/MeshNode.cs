using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace IdNet.Core;

/// <summary>The mesh agent. Wires a TUN device to an encrypted UDP data plane, discovering peers through the
/// coordination server and falling back to server relay when a direct path cannot be established.</summary>
public sealed class MeshNode : IAsyncDisposable
{
    public sealed record Options(IPEndPoint ServerControlTcp, IPEndPoint ServerUdp, bool ForceRelay = false);

    private readonly KeyPair _kp;
    private readonly byte[] _psk;
    private readonly ITun _tun;
    private readonly Options _opt;
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork); // bound to an ephemeral port in the ctor
    private TcpClient? _control;   // control-plane TCP connection (owned here so Dispose closes it -> server sees us leave)

    public string NodeIdHex { get; }
    public IPAddress? OverlayIp { get; private set; }   // assigned by the server on registration

    /// <summary>Raised when a peer's presence changes as seen through the directory: first sight = joined(true);
    /// PeerLeft from the server = left(false). Endpoint-only refreshes do NOT fire this. Carries the device hostname for display.</summary>
    public event Action<MeshPresence>? PeerPresenceChanged;

    private readonly ConcurrentDictionary<string, Peer> _peers = new();          // nodeIdHex -> peer
    private readonly ConcurrentDictionary<IPAddress, string> _ipToNode = new();  // overlay IP -> nodeIdHex

    public MeshNode(KeyPair kp, byte[] psk, ITun tun, Options opt)
    {
        _kp = kp; _psk = psk; _tun = tun; _opt = opt;
        NodeIdHex = Identity.Display(kp.Id);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); // reserve a local UDP port so receives work and WhoAmI reports it
    }

    /// <summary>Per-peer link state: identity, reachable endpoints, and the established session (if any).</summary>
    private sealed class Peer(byte[] pubKey)
    {
        public required string NodeIdHex { get; init; }
        public byte[] PubKey = pubKey;
        public IPAddress? OverlayIp;
        public string Hostname = "";                      // device name from the directory (display label)
        public List<IPEndPoint> Endpoints = new();

        // Session (populated once the handshake completes on either side).
        public CipherState? Send, Recv;
        public Handshake.PendingInitiator? Pending;   // set while we wait for HsReply
        public readonly Queue<byte[]> OutQueue = new();  // IP packets buffered until the session is ready

        public IPEndPoint? DirectEp;                  // endpoint confirmed directly reachable (via Pong/Data)
        public DateTime LastHandshakeAttemptUtc;
        public bool SessionReady => Send is not null && Recv is not null;
    }

    /// <summary>Connect to the server, register, and start all loops. Returns once registration completes.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var control = new TcpClient();
        await control.ConnectAsync(_opt.ServerControlTcp, ct).ConfigureAwait(false);
        _control = control; // own it so Dispose closes the socket and the server observes our departure (PeerLeft)
        var stream = control.GetStream();

        // Register with a membership MAC bound to our identity.
        var mac = Membership.ComputeMac(_psk, NodeIdHex, _kp.Public.ToHex()).ToHex();
        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = NodeIdHex, PubKeyHex = _kp.Public.ToHex(), Hostname = Dns.GetHostName(), AuthMac = mac }, ct).ConfigureAwait(false);

        // First message back must be our assignment + directory snapshot.
        if (await ControlFraming.ReadAsync(stream, ct) is Registered reg) ApplyRegistration(reg);
        else throw new InvalidOperationException("expected Registered response from server");

        _ = Task.Run(() => ControlReadLoopAsync(stream, ct), CancellationToken.None); // subsequent updates
        _ = Task.Run(() => UdpReceiveLoopAsync(ct), CancellationToken.None);
        _ = Task.Run(() => WhoAmILoopAsync(ct), CancellationToken.None);               // keep our observed addr fresh on server

        // Drive the data plane in the background so StartAsync returns once we're registered.
        _ = Task.Run(() => _tun.RunAsync(OnTunPacketAsync, ct), CancellationToken.None);
    }

    private void ApplyRegistration(Registered reg)
    {
        OverlayIp = IPAddress.Parse(reg.AssignedIp);
        foreach (var p in reg.Peers) UpsertPeer(p.NodeIdHex, Convert.FromHexString(p.PubKeyHex), p.OverlayIp, p.Hostname, p.Endpoints);
    }

    private void UpsertPeer(string nodeIdHex, byte[] pub, string? overlayIpStr, string? hostname, IReadOnlyList<string> endpoints)
    {
        var peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(pub) { NodeIdHex = id });
        if (!string.IsNullOrEmpty(hostname)) peer.Hostname = hostname; // device name is authoritative once known
        if (overlayIpStr is not null && IPAddress.TryParse(overlayIpStr, out var ip))
        {
            peer.OverlayIp = ip;
            _ipToNode[ip] = nodeIdHex;
        }
        foreach (var e in endpoints)
        {
            var ep = ParseEp(e);
            if (!peer.Endpoints.Contains(ep)) peer.Endpoints.Add(ep);
        }
    }

    /// <summary>Snapshot of currently-known peers for display: device name + overlay IP. Excludes this node.</summary>
    public IReadOnlyList<MeshPeer> GetPeers() => _peers.Values.Select(p => new MeshPeer(p.NodeIdHex, p.Hostname ?? "", p.OverlayIp?.ToString())).ToList();

    // ---- TUN -> encrypted UDP --------------------------------------------------------

    private async ValueTask OnTunPacketAsync(byte[] pkt, int len, CancellationToken ct)
    {
        var ip = ExtractDestination(pkt.AsSpan(0, len));
        if (ip is null || !_ipToNode.TryGetValue(ip, out var nodeIdHex)) return; // not addressed into the mesh

        var peer = _peers.GetOrAdd(nodeIdHex, id => new Peer(Array.Empty<byte>()) { NodeIdHex = id });
        await SendIpPacketAsync(peer, pkt.AsSpan(0, len).ToArray(), ct).ConfigureAwait(false);
    }

    private async Task SendIpPacketAsync(Peer peer, byte[] ipPacket, CancellationToken ct)
    {
        if (!peer.SessionReady)
        {
            lock (peer.OutQueue) peer.OutQueue.Enqueue(ipPacket); // buffer until the handshake completes
            await StartHandshakeAsync(peer, ct).ConfigureAwait(false);
            return;
        }

        var frame = peer.Send!.Seal(ipPacket);
        await SendFrameAsync(UdpType.Data, peer.NodeIdHex, frame, peer, ct).ConfigureAwait(false);
    }

    private async Task StartHandshakeAsync(Peer peer, CancellationToken ct)
    {
        if (peer.Pending is not null || peer.SessionReady) return; // already in flight / done

        var (pending, m1) = Handshake.Initiate(_kp.Private, peer.PubKey);
        peer.Pending = pending;
        peer.LastHandshakeAttemptUtc = DateTime.UtcNow;
        await SendFrameAsync(UdpType.HsInit, peer.NodeIdHex, m1, peer, ct).ConfigureAwait(false);
    }

    /// <summary>Send a data-plane frame to a peer: directly if we have a confirmed endpoint (and not forced relay),
    /// otherwise via the server which forwards it verbatim.</summary>
    private async Task SendFrameAsync(UdpType type, string dstNodeIdHex, byte[] body, Peer? peer, CancellationToken ct)
    {
        var datagram = Wire.Encode(type, _kp.Id, Identity.FromDisplay(dstNodeIdHex), body);

        if (!_opt.ForceRelay && peer?.DirectEp is not null)
            await _udp.SendAsync(datagram, peer.DirectEp, ct).ConfigureAwait(false);
        else if (!_opt.ForceRelay && peer?.Endpoints.Count > 0)
            await _udp.SendAsync(datagram, peer.Endpoints[0], ct).ConfigureAwait(false); // try first known candidate directly
        else
            await _udp.SendAsync(datagram, _opt.ServerUdp, ct).ConfigureAwait(false);      // relay through the server
    }

    // ---- UDP receive -> TUN ------------------------------------------------------------

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            if (!Wire.TryParse(r.Buffer, out var env)) continue; // not our protocol / foreign traffic

            try // a single malformed or forged packet must never kill the receive loop
            {
                switch (env.Type)
                {
                    case UdpType.HsInit: await OnHandshakeInit(env.SrcId, env.Body.ToArray(), r.RemoteEndPoint).ConfigureAwait(false); break;
                    case UdpType.HsReply: await OnHandshakeReply(env.SrcId, env.Body.ToArray()).ConfigureAwait(false); break;
                    case UdpType.Data: await OnData(env.SrcId, env.Body.ToArray(), r.RemoteEndPoint).ConfigureAwait(false); break;
                }
            }
            catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
        }
    }

    private async Task OnHandshakeInit(byte[] srcId, byte[] m1, IPEndPoint from)
    {
        var (done, msg2) = Handshake.Respond(m1.ToArray(), _kp.Private); // throws if forged -> ignore silently upstream? guard:
        var peer = GetOrCreatePeer(srcId, done.PeerStaticPub);

        lock (peer)
        {
            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            if (!from.Equals(_opt.ServerUdp)) peer.DirectEp = from; // came directly -> that endpoint works
        }

        await SendFrameAsync(UdpType.HsReply, Identity.Display(srcId), msg2, peer, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task OnHandshakeReply(byte[] srcId, byte[] m2)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer) || peer.Pending is null) return;

        Handshake done;
        try { done = peer.Pending.Complete(m2); }
        catch (CryptographicFailure) { return; } // forged/mismatched reply -> drop

        lock (peer)
        {
            peer.Send = new CipherState(done.SendKey!);
            peer.Recv = new CipherState(done.RecvKey!);
            peer.Pending = null;
        }
        await FlushQueueAsync(peer).ConfigureAwait(false); // deliver IP packets buffered during the handshake
    }

    private async Task OnData(byte[] srcId, byte[] frame, IPEndPoint from)
    {
        var nodeIdHex = Identity.Display(srcId);
        if (!_peers.TryGetValue(nodeIdHex, out var peer)) return;

        byte[]? ipPacket;
        lock (peer) ipPacket = peer.Recv?.Open(frame); // null on auth failure / replay -> drop
        if (ipPacket is not null && !from.Equals(_opt.ServerUdp)) peer.DirectEp ??= from;

        if (ipPacket is not null) _tun.Write(ipPacket);
    }

    private async Task FlushQueueAsync(Peer peer)
    {
        while (true)
        {
            byte[]? pkt = null;
            lock (peer.OutQueue) if (peer.OutQueue.Count > 0 && peer.SessionReady) pkt = peer.OutQueue.Dequeue(); else break;
            var frame = peer.Send!.Seal(pkt!);
            await SendFrameAsync(UdpType.Data, peer.NodeIdHex, frame, peer, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---- control plane updates -------------------------------------------------------

    private async Task ControlReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                switch (await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false))
                {
                    case null: return; // server closed the control channel

                    case PeerJoined j:
                        bool isNew = !_peers.ContainsKey(j.Peer.NodeIdHex);
                        UpsertPeer(j.Peer.NodeIdHex, Convert.FromHexString(j.Peer.PubKeyHex), j.Peer.OverlayIp, j.Peer.Hostname, j.Peer.Endpoints);
                        if (isNew) PeerPresenceChanged?.Invoke(new MeshPresence(j.Peer.NodeIdHex, j.Peer.Hostname ?? "", j.Peer.OverlayIp, true)); // first sight = join; later ones are endpoint refreshes
                        break;

                    case PeerLeft left when _peers.TryRemove(left.NodeIdHex, out var gone):
                        if (gone.OverlayIp is not null) _ipToNode.TryRemove(gone.OverlayIp, out _);
                        PeerPresenceChanged?.Invoke(new MeshPresence(left.NodeIdHex, gone.Hostname ?? "", gone.OverlayIp?.ToString(), false));
                        break;

                    case PunchHint h when _peers.TryGetValue(h.FromNodeIdHex, out var peer):
                        foreach (var e in h.Endpoints) { var ep = ParseEp(e); if (!peer.Endpoints.Contains(ep)) peer.Endpoints.Add(ep); }
                        await StartHandshakeAsync(peer, ct).ConfigureAwait(false); // opportunistically open a direct path
                        break;
                }
            }
        }
        catch (IOException) { /* control channel dropped */ }
        catch (ObjectDisposedException) { /* socket closed during shutdown */ }
        catch (OperationCanceledException) { /* ct cancelled while reading -> clean exit */ }
    }

    /// <summary>Periodically ask the server for our observed public endpoint so peers can reach us directly.</summary>
    private async Task WhoAmILoopAsync(CancellationToken ct)
    {
        var probe = Wire.Encode(UdpType.WhoAmI, _kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        while (!ct.IsCancellationRequested)
        {
            try { await _udp.SendAsync(probe, _opt.ServerUdp, ct).ConfigureAwait(false); } catch { /* transient */ }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    // ---- helpers ---------------------------------------------------------------------

    /// <summary>Reachable UDP endpoints learned for a peer (empty until the server broadcasts them). Test hook.</summary>
    public IReadOnlyList<IPEndPoint> GetEndpointsFor(string nodeIdHex) => _peers.TryGetValue(nodeIdHex, out var p) ? p.Endpoints : [];
    private Peer GetOrCreatePeer(byte[] srcId, byte[] pubKey) => _peers.GetOrAdd(Identity.Display(srcId), id => new Peer(pubKey) { NodeIdHex = id });

    /// <summary>Destination IPv4 from a raw IP packet (offset 16 in the fixed header). Returns null for non-IPv4.</summary>
    private static IPAddress? ExtractDestination(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 20 || (pkt[0] >> 4) != 4) return null; // IPv4 only in this MVP
        return new IPAddress(pkt.Slice(16, 4));
    }

    private static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    public async ValueTask DisposeAsync()
    {
        _udp.Dispose();
        _control?.Dispose(); // closing the control socket makes the server observe our departure and broadcast PeerLeft
        await Task.CompletedTask;
    }
}
