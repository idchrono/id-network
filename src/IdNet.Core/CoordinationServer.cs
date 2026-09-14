using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace IdNet.Core;

/// <summary>The coordination server (runs on the VPS). Responsibilities:</summary>
public sealed class CoordinationServer : IAsyncDisposable
{
    private readonly byte[] _psk;
    // Short-lived IP leases: a reconnecting node (its old control socket closes ~instantly on ForceReconnect) must get its
    // previous overlay IP back, otherwise the tun keeps the old address while the directory advertises a new one.
    private readonly Dictionary<string, (string Ip, DateTime Utc)> _ipLeases = new();
    private static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(5);
    private readonly Action<string>? _diag; // optional verbose sink (connection lifecycle, UDP counters) — null in tests
    private long _udpRx, _udpDropped, _udpRelayed; // data-plane visibility: is the forwarded port actually delivering?
    private readonly TimeSpan _presenceTimeout; // members silent longer than this are evicted by the reaper
    private readonly TcpListener _tcp;
    private readonly UdpClient _udp;
    private readonly StealthBox _udpBox; // parse-only: accepts stealth datagrams from obfuscated clients (responses stay plain — receivers dual-parse)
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

    /// <summary>Raised when a control connection is refused (bad membership MAC or malformed frame). Carries the remote
    /// address so an operator can spot misconfigured clients — wrong PSK, old build, port-forward to the wrong host.</summary>
    public event Action<RegistrationRefused>? RegistrationRefused;

    /// <summary>A connected mesh member.</summary>
    private sealed class Member(string nodeIdHex, string pubKeyHex, string overlayIp, string hostname, bool gateway)
    {
        public string NodeIdHex = nodeIdHex;
        public string PubKeyHex = pubKeyHex;
        public string OverlayIp = overlayIp;
        public string Hostname = hostname;      // device name from registration (display label)
        public bool IsGateway = gateway;         // advertises internet exit for full-tunnel clients
        public string? ClientVersion;            // app build stamp reported at registration (diagnostics only)
        public TcpClient? ControlConn;
        public Stream? ControlStream; // the member's MODE-AWARE stream (crypto-wrapped when stealth) — never write raw to ControlConn.GetStream(): broadcasts leaked plaintext into sealed sessions
        public IPEndPoint? ObservedUdp;   // learned from WhoAmI or any relayed packet's source

        /// <summary>Refreshed on every control frame received (incl. pings). The presence reaper evicts members
        /// silent for longer than the timeout — authoritative liveness even when a NAT blackholes the socket.</summary>
        public DateTime LastSeenUtc = DateTime.UtcNow;

        /// <summary>Serializes writes to this member's control stream: broadcasts, registration replies and pongs
        /// all target it from different threads; interleaved frames would corrupt the length-prefixed JSON.</summary>
        public readonly SemaphoreSlim SendGate = new(1, 1);
    }

    /// <param name="psk">Network membership secret (shared with nodes).</param>
    /// <param name="tcpPort">Control-plane TCP port (0 = ephemeral, read back via TcpPort after Start).</param>
    /// <param name="udpPort">Data-plane UDP port for whoami/relay.</param>
    /// <param name="presenceTimeout">Evict members whose control channel has been silent this long (default 45 s;
    /// nodes ping every 15 s). Short values exist for tests only.</param>
    public CoordinationServer(byte[] psk, int tcpPort, int udpPort, TimeSpan? presenceTimeout = null, Action<string>? diag = null)
    {
        _psk = psk;
        _diag = diag; // verbose per-connection / UDP diagnostics for the serve console
        _presenceTimeout = presenceTimeout ?? TimeSpan.FromSeconds(45);
        _tcp = new TcpListener(IPAddress.Any, tcpPort);
        _udp = new UdpClient(udpPort); // binds immediately (ephemeral when 0)
        _udpBox = new StealthBox(StealthBox.DeriveKey(psk, "idnet-stealth-udp-v1"));
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _tcp.Start();
        TcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_cts.Token);
        _ = UdpLoopAsync(_cts.Token);
        _ = PresenceReaperAsync(_cts.Token); // evict members whose heartbeat went silent (half-open NAT links never close)
        if (_diag is not null) _ = StatsLoopAsync(_cts.Token); // periodic UDP visibility when diagnostics are on

    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            int members; lock (_gate) members = _members.Count;
            _diag?.Invoke($"udp: rx={Interlocked.Read(ref _udpRx)} relayed={Interlocked.Read(ref _udpRelayed)} dropped={Interlocked.Read(ref _udpDropped)}, members={members}"); // dropped>0 with rx==0 => wrong PSK or port not really forwarded; rx growing but clients see nothing => forward points elsewhere
        }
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
        Member? self = null; // bound after a successful Register; carries the send gate + liveness clock for this connection
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        _diag?.Invoke($"tcp: connection from {remote}");
        try
        {
            using var stream = (Stream)ControlCryptoStream.ForServer(client.GetStream(), _psk, diag: m => _diag?.Invoke($"{remote}: {m}")); // sniffs the first frame: plain JSON or stealth box; replies follow the client's mode
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct).ConfigureAwait(false);
                if (msg is null) break; // peer closed

                self?.LastSeenUtc = DateTime.UtcNow; // any frame — including pings — proves the member is alive

                switch (msg)
                {
                    case Register reg:
                        self = await OnRegister(reg, client, stream, ct).ConfigureAwait(false);
                        nodeIdHex = self?.NodeIdHex;
                        if (self is null) return; // rejected — RegisterRejected already sent; finally closes the socket
                        break;
                    case PunchRequest pr when nodeIdHex is not null:
                        OnPunchRequest(nodeIdHex, pr);
                        break;
                    case ControlPing when self is not null: // heartbeat reply keeps the node's own liveness clock fresh too
                        await SendOnGateAsync(self, stream, new ControlPong(), ct).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (IOException e) { _diag?.Invoke($"tcp: {remote} reset — {e.Message}"); } // connection reset mid-session
        finally
        {
            // Only evict if this connection is still the member's live one: a reconnecting node rebinds ControlConn to its
            // new socket first, and a presence-reaped member was already removed — neither should be double-counted as gone.
            bool mine = false;
            lock (_gate) mine = nodeIdHex is not null && _members.TryGetValue(nodeIdHex!, out var cur) && ReferenceEquals(cur, self) && self!.ControlConn == client;
            if (mine) RemoveMember(nodeIdHex!);
            _diag?.Invoke($"tcp: {remote} closed{(nodeIdHex is null ? " (never registered)" : $" node={nodeIdHex[..Math.Min(8, nodeIdHex.Length)]}")}");
            client.Dispose();
        }
    }

    private async Task<Member?> OnRegister(Register reg, TcpClient client, Stream stream, CancellationToken ct)
    {
        // Verify membership MAC bound to this identity before admitting. A silent null left rejected clients hanging
        // on the response read forever (observed in the wild: "registering…" with no error) — answer, then close.
        string? rejectReason = null;
        try { if (!Membership.VerifyMac(_psk, reg.NodeIdHex, reg.PubKeyHex, Convert.FromHexString(reg.AuthMac))) rejectReason = "membership MAC mismatch (wrong PSK?)"; }
        catch (FormatException) { rejectReason = "malformed AuthMac in register frame"; } // not valid hex — likely a foreign or corrupted client
        if (rejectReason is not null)
        {
            try { await ControlFraming.WriteAsync(stream, new RegisterRejected { Reason = rejectReason }, ct).ConfigureAwait(false); } catch (IOException) { /* client already gone */ }
            RegistrationRefused?.Invoke(new RegistrationRefused(RefusedAddr(client), reg.NodeIdHex ?? "", reg.Hostname ?? "", rejectReason));
            return null;
        }

        List<PeerEntry> snapshot;
        string assignedIp, displayName; bool isNewMember; Member member;
        lock (_gate)
        {
            isNewMember = !_members.ContainsKey(reg.NodeIdHex);
            member = _members.TryGetValue(reg.NodeIdHex, out var existing) && existing != null
                ? existing : AddMemberLocked(reg);
            if (!string.IsNullOrEmpty(reg.Hostname)) member.Hostname = reg.Hostname; // refresh device name on (re)register
            member.IsGateway = reg.Gateway;                                          // gateway advertisement may change
            if (!string.IsNullOrEmpty(reg.ClientVersion)) member.ClientVersion = reg.ClientVersion; // newest build wins across reconnects
            member.ControlConn = client;   // (re)bind the live control connection
            member.ControlStream = stream; // and its mode-aware wrapper — all server->client writes go through it
            assignedIp = member.OverlayIp;
            displayName = member.Hostname;

            snapshot = _members.Values.Where(m => m.NodeIdHex != reg.NodeIdHex).Select(ToEntry).ToList();
        }

        await SendOnGateAsync(member, stream, new Registered { AssignedIp = assignedIp, Peers = snapshot, ServerVersion = AppVersion.Current }, ct).ConfigureAwait(false);

        // Tell everyone else about the newcomer.
        Broadcast(new PeerJoined { Peer = ToEntry(_members[reg.NodeIdHex]) }, except: reg.NodeIdHex);
        if (isNewMember) PresenceChanged?.Invoke(new MeshPresence(reg.NodeIdHex, displayName, assignedIp, true, member.ClientVersion ?? "")); // genuine join only, not reconnects
        return member;
    }

    private Member AddMemberLocked(Register reg)
    {
        var ip = TakeLeaseLocked(reg.NodeIdHex) ?? AllocateIp(); // reconnect within the lease window keeps its old address (the tun still holds it!)
        _ipLeases.Remove(reg.NodeIdHex);                        // active again — no longer a candidate for reuse by someone else
        var m = new Member(reg.NodeIdHex, reg.PubKeyHex, ip, reg.Hostname, reg.Gateway);
        _members[reg.NodeIdHex] = m;
        return m;
    }

    private string? TakeLeaseLocked(string nodeIdHex)
    {
        if (!_ipLeases.TryGetValue(nodeIdHex, out var lease)) return null;
        _ipLeases.Remove(nodeIdHex); // expired or not, it's consumed either way (caller falls back to a fresh allocation when expired)
        return DateTime.UtcNow - lease.Utc <= LeaseTtl ? lease.Ip : null;
    }

    private void OnPunchRequest(string fromNodeId, PunchRequest req)
    {
        // Forward a hint to the target so it can start punching toward us too. Include our observed endpoint.
        Member? from, to;
        lock (_gate) { _members.TryGetValue(fromNodeId, out from); _members.TryGetValue(req.ToNodeIdHex, out to); }
        if (from?.ControlConn is null || to?.ControlConn is null) return;

        var eps = new List<string>();
        if (from.ObservedUdp is not null) eps.Add(FromEp(from.ObservedUdp));
        _ = SafeSendAsync(to, new PunchHint { FromNodeIdHex = fromNodeId, Endpoints = eps });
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

            if (!Wire.TryParseAny(r.Buffer, _udpBox, out var env)) { Interlocked.Increment(ref _udpDropped); continue; } // not our protocol (plain magic or stealth box) — wrong PSK or foreign noise
            Interlocked.Increment(ref _udpRx);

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
                        Interlocked.Increment(ref _udpRelayed);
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
        ClientVersion = string.IsNullOrEmpty(m.ClientVersion) ? null : m.ClientVersion, // omitted on the wire when unknown (old client)
        Endpoints = m.ObservedUdp is null ? [] : [FromEp(m.ObservedUdp)],
    };

    private static string RefusedAddr(TcpClient c) => c.Client.RemoteEndPoint is IPEndPoint ep ? $"{ep.Address}:{ep.Port}" : "unknown";

    private static string FromEp(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";
    public static IPEndPoint ParseEp(string s) { var p = s.Split(':'); return new IPEndPoint(IPAddress.Parse(p[0]), int.Parse(p[1])); }

    private void Broadcast(ControlMessage msg, string? except)
    {
        List<Member> targets;
        lock (_gate) targets = _members.Values.Where(m => m.NodeIdHex != except && m.ControlConn is not null).ToList();
        foreach (var t in targets) _ = SafeSendAsync(t, msg);
    }

    private static async Task SafeSendAsync(Member target, ControlMessage msg)
    {
        var stream = target.ControlStream; // may be replaced by a re-registration mid-flight; the gate keeps frames atomic per member either way
        if (stream is null || target.ControlConn?.Connected != true) return;
        try { await SendOnGateAsync(target, stream, msg, CancellationToken.None).ConfigureAwait(false); }
        catch { /* peer vanished; cleanup happens on its read loop */ }
    }

    /// <summary>Writes one control frame to a member's stream under the member's send gate — broadcasts, registration
    /// replies and pongs run on different threads and would otherwise interleave length-prefixed JSON.</summary>
    private static async Task SendOnGateAsync(Member m, Stream stream, ControlMessage msg, CancellationToken ct)
    {
        await m.SendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false); }
        finally { m.SendGate.Release(); }
    }

    /// <summary>Drops members whose control heartbeat went silent (a blackholed NAT never delivers a FIN, so the
    /// read loop would hang forever otherwise). Eviction reuses the normal departure path: directory update + event.</summary>
    private async Task PresenceReaperAsync(CancellationToken ct)
    {
        var period = TimeSpan.FromMilliseconds(Math.Max(200, _presenceTimeout.TotalMilliseconds / 3)); // tests shrink the timeout; production stays at a calm ~15 s sweep
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(period, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }

            List<string> stale;
            lock (_gate)
                stale = _members.Values.Where(m => DateTime.UtcNow - m.LastSeenUtc > _presenceTimeout).Select(m => m.NodeIdHex).ToList();
            foreach (var id in stale) RemoveMember(id); // also closes nothing here — the member's own read loop exits when its dead socket finally errors out
        }
    }

    private void RemoveMember(string nodeIdHex)
    {
        string? overlayIp = null, hostname = ""; bool removedAny = false;
        lock (_gate) if ((removedAny = _members.Remove(nodeIdHex, out var m))) { overlayIp = m!.OverlayIp; hostname = m.Hostname ?? ""; if (overlayIp is not null) _ipLeases[nodeIdHex] = (overlayIp, DateTime.UtcNow); } // lease the address for a quick reconnect
        if (!removedAny) return; // already gone (e.g. a re-registering peer's stale connection closing)

        Broadcast(new PeerLeft { NodeIdHex = nodeIdHex }, except: null);
        PresenceChanged?.Invoke(new MeshPresence(nodeIdHex, hostname, overlayIp, false));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _tcp.Stop();

        // Close live control connections so nodes observe EOF immediately and reconnect elsewhere instead of waiting out a dead link.
        List<Member> members;
        lock (_gate) { members = [.. _members.Values]; _members.Clear(); }
        foreach (var m in members) try { m.ControlConn?.Dispose(); } catch { /* already gone */ }

        _udp.Dispose();
        _udpBox.Dispose();
    }
}
