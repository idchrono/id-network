using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace IdNet.Core;

/// <summary>The coordination server (runs on the VPS). Responsibilities:</summary>
public sealed class CoordinationServer : IAsyncDisposable
{
    private readonly byte[] _psk;
    private readonly TcpListener _tcp;
    private readonly UdpClient _udp;
    private CancellationTokenSource _cts = new();

    // Registry: nodeId(hex) -> member. Guarded by _gate for mutations that must be atomic w.r.t. broadcasts.
    private readonly object _gate = new();
    private readonly Dictionary<string, Member> _members = new();
    private uint _nextIp; // counter into 100.64.0.0/16

    public int TcpPort { get; private set; }
    public int UdpPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>Raised when a member's presence changes: first admitted = joined(true); control connection dropped = left(false).
    /// Carries the device hostname (when known) so the CLI can label members by name. Core stays free of console I/O.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>A connected mesh member.</summary>
    private sealed class Member(string nodeIdHex, string pubKeyHex, string overlayIp, string hostname, bool gateway)
    {
        public string NodeIdHex = nodeIdHex;
        public string PubKeyHex = pubKeyHex;
        public string OverlayIp = overlayIp;
        public string Hostname = hostname;      // device name from registration (display label)
        public bool IsGateway = gateway;         // advertises internet exit for full-tunnel clients
        public TcpClient? ControlConn;
        public IPEndPoint? ObservedUdp;   // learned from WhoAmI or any relayed packet's source
    }

    /// <param name="psk">Network membership secret (shared with nodes).</param>
    /// <param name="tcpPort">Control-plane TCP port (0 = ephemeral, read back via TcpPort after Start).</param>
    /// <param name="udpPort">Data-plane UDP port for whoami/relay.</param>
    public CoordinationServer(byte[] psk, int tcpPort, int udpPort)
    {
        _psk = psk;
        _tcp = new TcpListener(IPAddress.Any, tcpPort);
        _udp = new UdpClient(udpPort); // binds immediately (ephemeral when 0)
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _tcp.Start();
        TcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_cts.Token);
        _ = UdpLoopAsync(_cts.Token);
    }

    // ---- Control plane (TCP) ---------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = HandleControlAsync(client, ct); // fire-and-forget per connection
        }
    }

    private async Task HandleControlAsync(TcpClient client, CancellationToken ct)
    {
        string? nodeIdHex = null;
        try
        {
            using var stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false);
                if (msg is null) break; // peer closed

                switch (msg)
                {
                    case Register reg:
                        nodeIdHex = await OnRegister(reg, client, stream, ct).ConfigureAwait(false);
                        break;
                    case PunchRequest pr when nodeIdHex is not null:
                        OnPunchRequest(nodeIdHex, pr);
                        break;
                }
            }
        }
        catch (IOException) { /* connection reset */ }
        finally
        {
            if (nodeIdHex is not null) RemoveMember(nodeIdHex);
            client.Dispose();
        }
    }

    private async Task<string?> OnRegister(Register reg, TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        // Verify membership MAC bound to this identity before admitting.
        if (!Membership.VerifyMac(_psk, reg.NodeIdHex, reg.PubKeyHex, Convert.FromHexString(reg.AuthMac)))
            return null;

        List<PeerEntry> snapshot;
        string assignedIp, displayName; bool isNewMember;
        lock (_gate)
        {
            isNewMember = !_members.ContainsKey(reg.NodeIdHex);
            var member = _members.TryGetValue(reg.NodeIdHex, out var existing) && existing != null
                ? existing : AddMemberLocked(reg);
            if (!string.IsNullOrEmpty(reg.Hostname)) member.Hostname = reg.Hostname; // refresh device name on (re)register
            member.IsGateway = reg.Gateway;                                          // gateway advertisement may change
            member.ControlConn = client; // (re)bind the live control connection
            assignedIp = member.OverlayIp;
            displayName = member.Hostname;

            snapshot = _members.Values.Where(m => m.NodeIdHex != reg.NodeIdHex).Select(ToEntry).ToList();
        }

        await ControlFraming.WriteAsync(stream, new Registered { AssignedIp = assignedIp, Peers = snapshot }, ct).ConfigureAwait(false);

        // Tell everyone else about the newcomer.
        Broadcast(new PeerJoined { Peer = ToEntry(_members[reg.NodeIdHex]) }, except: reg.NodeIdHex);
        if (isNewMember) PresenceChanged?.Invoke(new MeshPresence(reg.NodeIdHex, displayName, assignedIp, true)); // genuine join only, not reconnects
        return reg.NodeIdHex;
    }

    private Member AddMemberLocked(Register reg)
    {
        var ip = AllocateIp();
        var m = new Member(reg.NodeIdHex, reg.PubKeyHex, ip, reg.Hostname, reg.Gateway);
        _members[reg.NodeIdHex] = m;
        return m;
    }

    private void OnPunchRequest(string fromNodeId, PunchRequest req)
    {
        // Forward a hint to the target so it can start punching toward us too. Include our observed endpoint.
        Member? from, to;
        lock (_gate) { _members.TryGetValue(fromNodeId, out from); _members.TryGetValue(req.ToNodeIdHex, out to); }
        if (from?.ControlConn is null || to?.ControlConn is null) return;

        var eps = new List<string>();
        if (from.ObservedUdp is not null) eps.Add(FromEp(from.ObservedUdp));
        _ = SafeSendAsync(to.ControlConn, new PunchHint { FromNodeIdHex = fromNodeId, Endpoints = eps });
    }

    // ---- Data plane (UDP): whoami + relay -------------------------------------------

    private async Task UdpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            if (!Wire.TryParse(r.Buffer, out var env)) continue; // not our protocol

            switch (env.Type)
            {
                case UdpType.WhoAmI:
                    await _udp.SendAsync(Wire.Encode(UdpType.WhoAmIResp, Array.Empty<byte>(), env.SrcId, Wire.EncodeEndpoint(r.RemoteEndPoint)), r.RemoteEndPoint).ConfigureAwait(false);
                    RecordObserved(env.SrcId, r.RemoteEndPoint);
                    break;

                default: // relay any peer-directed frame verbatim to its destination endpoint
                    if (env.DstId.Length == 16)
                    {
                        RecordObserved(env.SrcId, r.RemoteEndPoint); // relaying also reveals the sender's address
                        RelayTo(env.DstId, r.Buffer);
                    }
                    break;
            }
        }
    }

    private void RelayTo(byte[] dstId, byte[] originalDatagram)
    {
        Member? target = FindByNodeId(dstId);
        if (target?.ObservedUdp is not null) _udp.Send(originalDatagram, target.ObservedUdp); // don't know where to send -> drop
    }

    /// <summary>Record a node's observed public UDP endpoint; when newly learned, rebroadcast the directory entry
    /// so peers can reach it directly instead of relying on relay.</summary>
    private void RecordObserved(byte[] nodeId, IPEndPoint ep)
    {
        Member? m = null; bool learned = false;
        lock (_gate) if (_members.TryGetValue(Identity.Display(nodeId), out var mm))
            if (mm.ObservedUdp is null || !mm.ObservedUdp.Equals(ep)) { mm.ObservedUdp = ep; m = mm; learned = true; }

        if (learned && m is not null) Broadcast(new PeerJoined { Peer = ToEntry(m) }, except: null);
    }

    // ---- helpers ---------------------------------------------------------------------

    private Member? FindByNodeId(byte[] id) => _members.TryGetValue(Identity.Display(id), out var m) ? m : null;

    private string AllocateIp()
    {
        uint n = ++_nextIp; // start at 100.64.0.1 (skip .0 network and .1 gateway-ish)
        return $"100.64.{(n >> 8) & 0xFF}.{n & 0xFF}";
    }

    private PeerEntry ToEntry(Member m) => new()
    {
        NodeIdHex = m.NodeIdHex, PubKeyHex = m.PubKeyHex, OverlayIp = m.OverlayIp, Hostname = m.Hostname ?? "", Gateway = m.IsGateway,
        Endpoints = m.ObservedUdp is null ? [] : [FromEp(m.ObservedUdp)],
    };

    private static string FromEp(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";
    public static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    private void Broadcast(ControlMessage msg, string? except)
    {
        List<Member> targets;
        lock (_gate) targets = _members.Values.Where(m => m.NodeIdHex != except && m.ControlConn is not null).ToList();
        foreach (var t in targets) _ = SafeSendAsync(t.ControlConn!, msg);
    }

    private static async Task SafeSendAsync(TcpClient conn, ControlMessage msg)
    {
        try { if (conn.Connected) await ControlFraming.WriteAsync(conn.GetStream(), msg, CancellationToken.None).ConfigureAwait(false); }
        catch { /* peer vanished; cleanup happens on its read loop */ }
    }

    private void RemoveMember(string nodeIdHex)
    {
        string? overlayIp = null, hostname = ""; bool removedAny = false;
        lock (_gate) if ((removedAny = _members.Remove(nodeIdHex, out var m))) { overlayIp = m!.OverlayIp; hostname = m.Hostname ?? ""; }
        if (!removedAny) return; // already gone (e.g. a re-registering peer's stale connection closing)

        Broadcast(new PeerLeft { NodeIdHex = nodeIdHex }, except: null);
        PresenceChanged?.Invoke(new MeshPresence(nodeIdHex, hostname, overlayIp, false));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _tcp.Stop();
        _udp.Dispose();
    }
}
