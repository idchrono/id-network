using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Logging;

namespace IdNet.Core.Net;

/// <summary>Userspace relay behind the Firewall page's port forwards: while connected, binds one TCP listener plus one
/// UDP socket per rule on the node's CURRENT overlay IP and relays every flow to the rule's target — mesh peers reach
/// LAN devices through the opened port, everything else is dropped. Binding the overlay IP only means the port never
/// surfaces on LAN/WAN interfaces; listeners live only while the session does (apply-at-connect like the routing
/// settings). Sources must sit in <see cref="ExitNode.OverlaySpace"/> (100.64.0.0/10); targets see the host's LAN IP
/// as source (NAT-like). Lives in Core so desktop (via <c>Engine</c>) and Android (via its own VpnService flow) share
/// one implementation. <see cref="Apply"/> reconciles against the last-applied (bind IP, rules) — open/close the deltas
/// only; a bind failure leaves that rule inactive with a diag line and the next apply retries it.</summary>
public sealed class PortForwarder : IAsyncDisposable, IDisposable
{
    private const int MaxConnectionsPerRule = 64;
    private const int MaxFlowsPerRule = 512;
    private static readonly TimeSpan DefaultFlowIdleTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<IReadOnlyList<PortForwardRule>> _rules;
    private readonly Func<IPAddress?> _bindIp;
    private readonly Action<string> _diag;
    private readonly bool _allowLoopbackTests;
    private readonly TimeSpan _flowIdleTimeout;
    private readonly object _gate = new();
    private readonly Dictionary<string, RuleState> _applied = [];
    private IPAddress? _lastBindIp;
    private bool _disposed;

    /// <summary>Sets up the relay sources: rules are read LIVE at every <see cref="Apply"/> (store mutations between
    /// applies must be seen next apply), <paramref name="bindIp"/> is the session's current overlay IP (null = not
    /// connected), <paramref name="diag"/> receives log lines (wired to AppLog-style sinks by callers). The test flag
    /// skips the overlay-space source check so tests can run on 127.0.0.1.</summary>
    public PortForwarder(Func<IReadOnlyList<PortForwardRule>> rules, Func<IPAddress?> bindIp, Action<string> diag, bool allowLoopbackTests = false)
        : this(rules, bindIp, diag, allowLoopbackTests, DefaultFlowIdleTimeout)
    {
    }

    /// <summary>Test seam: the same relay with a shorter UDP flow idle timeout, so idle-flow eviction is observable in
    /// well under a second. Production always runs the 60 s default.</summary>
    internal PortForwarder(Func<IReadOnlyList<PortForwardRule>> rules, Func<IPAddress?> bindIp, Action<string> diag, bool allowLoopbackTests,
        TimeSpan flowIdleTimeout)
    {
        _rules = rules;
        _bindIp = bindIp;
        _diag = diag;
        _allowLoopbackTests = allowLoopbackTests;
        _flowIdleTimeout = flowIdleTimeout;
    }

    /// <summary>Live UDP flows across every applied rule (test observability for the idle sweep).</summary>
    internal int UdpFlowCount
    {
        get
        {
            lock (_gate)
            {
                return _applied.Values.Sum(state => state.FlowCount);
            }
        }
    }

    /// <summary>Whether <paramref name="source"/> sits in the overlay space <see cref="ExitNode.OverlaySpace"/>
    /// (100.64.0.0/10). IPv6 sources fail the IPv4 range check implicitly.</summary>
    public static bool IsOverlaySource(IPAddress? source)
    {
        if (source is null || source.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = source.GetAddressBytes();
        // 100.64.0.0/10: first two octets fixed to 100.64, third octet masked 0b11000000 — covers 100.64.0.0..100.127.255.255
        return bytes[0] == 100 && (bytes[1] & 0b11000000) == 0b01000000;
    }

    /// <summary>Reconcile the running listeners against the current (bind IP, rules): open what is new, close what was
    /// removed or changed. No-op when nothing changed. Busy ports and failed binds are logged and leave the rule
    /// inactive — the next apply retries them.</summary>
    public void Apply()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var ip = _bindIp();
            var rules = _rules();
            if (ip is null)
            {
                if (_lastBindIp is not null || _applied.Count > 0)
                {
                    CloseAllLocked();
                    _diag("port-forward: no overlay IP — all forwards closed");
                }

                _lastBindIp = null;
                return;
            }

            if (ip.Equals(_lastBindIp) && RulesEqualLocked(rules))
            {
                return; // nothing changed — no churn
            }

            var wanted = rules.DistinctBy(r => r.Id).ToDictionary(r => r.Id, r => r);
            foreach (var (id, state) in _applied)
            {
                if (!wanted.TryGetValue(id, out var rule) || state.Rule.ListenPort != rule.ListenPort
                    || state.Rule.TargetIp != rule.TargetIp || state.Rule.TargetPort != rule.TargetPort)
                {
                    state.Dispose();
                    _applied.Remove(id);
                }
            }

            foreach (var rule in wanted.Values)
            {
                if (_applied.ContainsKey(rule.Id))
                {
                    continue;
                }

                try
                {
                    _applied[rule.Id] = RuleState.Start(rule, ip, _diag, _allowLoopbackTests, _flowIdleTimeout);
                }
                catch (Exception ex)
                {
                    _diag($"port-forward: rule {rule.Id} port {rule.ListenPort} inactive — {ex.Message}"); // retried by the next apply
                }
            }

            _lastBindIp = ip;
        }
    }

    /// <summary>Closes every listener, UDP socket and relayed flow.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseAllLocked();
        }

        await Task.CompletedTask;
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void CloseAllLocked()
    {
        foreach (var state in _applied.Values)
        {
            state.Dispose();
        }

        _applied.Clear();
        _lastBindIp = null;
    }

    private bool RulesEqualLocked(IReadOnlyList<PortForwardRule> rules)
    {
        if (rules.Count != _applied.Count)
        {
            return false;
        }

        foreach (var rule in rules)
        {
            if (!_applied.TryGetValue(rule.Id, out var state) || state.Rule != rule)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class RuleState : IAsyncDisposable, IDisposable
    {
        private readonly PortForwardRule _rule;
        private readonly IPAddress _bindIp;
        private readonly Action<string> _diag;
        private readonly DiagThrottle _diagThrottle = new(); // per-datagram failure lines: 1 per 30 s per kind, `(+N suppressed)`
        private readonly bool _allowLoopbackTests;
        private readonly TimeSpan _flowIdleTimeout;
        private readonly TcpListener? _tcp;
        private readonly UdpClient? _udp;
        private readonly CancellationTokenSource _life = new();
        private readonly Task _tcpLoop;
        private readonly Task _udpLoop;
        private readonly ConcurrentDictionary<IPEndPoint, UdpFlow> _flows = [];
        private readonly object _flowGate = new(); // serializes the receive path's lookup/create/send against the sweep timer's evictions
        private readonly ConcurrentQueue<Task> _connections = [];
        private readonly Timer _sweepTimer;
        private int _connectionCount;

        private RuleState(PortForwardRule rule, IPAddress bindIp, Action<string> diag, bool allowLoopbackTests, TimeSpan flowIdleTimeout)
        {
            _rule = rule;
            _bindIp = bindIp;
            _diag = diag;
            _allowLoopbackTests = allowLoopbackTests;
            _flowIdleTimeout = flowIdleTimeout;
            var target = IPAddress.Parse(rule.TargetIp);
            _tcp = new TcpListener(new IPEndPoint(bindIp, rule.ListenPort));
            _tcp.Start();
            _udp = new UdpClient(new IPEndPoint(bindIp, rule.ListenPort));
            // idle flows are swept on a clock, not on the next inbound datagram: a burst followed by silence must still release
            // its sockets and reply loops — a tick of half the timeout bounds eviction at FlowIdleTimeout + one tick
            var tick = TimeSpan.FromTicks(Math.Max(flowIdleTimeout.Ticks / 2, TimeSpan.FromMilliseconds(10).Ticks));
            _sweepTimer = new Timer(_ => SweepIdleFlows(), null, tick, tick);
            _tcpLoop = TcpLoop(target);
            _udpLoop = UdpLoop(target);
        }

        public PortForwardRule Rule => _rule;

        public int FlowCount => _flows.Count;

        public static RuleState Start(PortForwardRule rule, IPAddress bindIp, Action<string> diag, bool allowLoopbackTests, TimeSpan flowIdleTimeout)
        {
            var state = new RuleState(rule, bindIp, diag, allowLoopbackTests, flowIdleTimeout);
            state._diag($"port-forward: rule {rule.Id} listening on {bindIp}:{rule.ListenPort} → {rule.TargetIp}:{rule.TargetPort}");
            return state;
        }

        private async Task TcpLoop(IPAddress target)
        {
            while (!_life.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _tcp!.AcceptTcpClientAsync(_life.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!_life.IsCancellationRequested)
                    {
                        _diag($"port-forward: rule {_rule.Id} accept failed — {ex.Message}");
                    }

                    break;
                }

                HandleTcp(client, target);
            }
        }

        private void HandleTcp(TcpClient client, IPAddress target)
        {
            var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
            if (!_allowLoopbackTests && !IsOverlaySource(remote.Address))
            {
                client.Dispose(); // non-mesh source (LAN neighbour scanning, etc.) — dropped
                return;
            }

            if (Interlocked.Increment(ref _connectionCount) > MaxConnectionsPerRule)
            {
                Interlocked.Decrement(ref _connectionCount);
                client.Dispose(); // cap overflow: accepted then closed immediately
                return;
            }

            _ = RelayTcpAsync(client, target);
        }

        private async Task RelayTcpAsync(TcpClient client, IPAddress target)
        {
            TcpClient? upstream = null;
            try
            {
                upstream = new TcpClient();
                await upstream.ConnectAsync(target, _rule.TargetPort, _life.Token);
                using var link = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                // both directions run to completion: a client that half-closes after its request (`nc -N`) must still get the
                // whole reply, so EOF on one side only shuts down the other side's send, and the sockets go only after both end
                await Task.WhenAll(PumpAsync(client, upstream, link), PumpAsync(upstream, client, link));
            }
            catch (Exception) { /* relay ended — cleanup below */ }
            finally
            {
                client.Dispose();
                upstream?.Dispose();
                Interlocked.Decrement(ref _connectionCount);
            }
        }

        /// <summary>One relay direction: copies until <paramref name="from"/> reaches EOF, then half-closes <paramref name="to"/>
        /// (FIN) so its peer sees the end of the stream while the reverse direction keeps flowing. A reset or any other failure
        /// cancels <paramref name="link"/>, which ends the opposite direction as well.</summary>
        private static async Task PumpAsync(TcpClient from, TcpClient to, CancellationTokenSource link)
        {
            try
            {
                await from.GetStream().CopyToAsync(to.GetStream(), link.Token);
                to.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception)
            {
                link.Cancel(); // a broken direction ends the pair — the other copy must never wait forever
            }
        }

        private async Task UdpLoop(IPAddress target)
        {
            while (!_life.IsCancellationRequested)
            {
                try
                {
                    var received = await _udp!.ReceiveAsync(_life.Token);
                    HandleDatagram(received, target);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_life.IsCancellationRequested)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _diagThrottle.Log(_diag, "udp-receive", $"port-forward: rule {_rule.Id} UDP receive failed — {ex.Message}");
                }
            }
        }

        private void HandleDatagram(UdpReceiveResult received, IPAddress target)
        {
            if (!_allowLoopbackTests && !IsOverlaySource(received.RemoteEndPoint.Address))
            {
                return; // non-mesh source — dropped
            }

            lock (_flowGate) // the sweep cannot dispose a flow between its lookup and the send below
            {
                ForwardLocked(received, target);
            }
        }

        private void ForwardLocked(UdpReceiveResult received, IPAddress target)
        {
            if (_life.IsCancellationRequested)
            {
                return; // the rule is being torn down — no new flow may outlive it
            }

            var key = received.RemoteEndPoint;
            if (_flows.TryGetValue(key, out var flow) && !flow.Outgoing.Client.Connected)
            {
                _flows.TryRemove(key, out _); // the outgoing socket died underneath us — reopen below
                flow.Dispose();
                flow = null;
            }

            if (flow is null)
            {
                if (_flows.Count >= MaxFlowsPerRule)
                {
                    return; // cap: overflow datagram dropped, the flow table stays bounded
                }

                var outgoing = new UdpClient();
                try
                {
                    outgoing.Connect(target, _rule.TargetPort);
                }
                catch (Exception ex)
                {
                    outgoing.Dispose();
                    _diagThrottle.Log(_diag, "udp-flow", $"port-forward: rule {_rule.Id} UDP flow to target failed — {ex.Message}");
                    return;
                }

                flow = new UdpFlow(outgoing, key);
                _flows[key] = flow;
                _ = ReplyLoop(flow);
            }

            flow.Touch();
            _ = flow.Outgoing.SendAsync(received.Buffer, received.Buffer.Length);
        }

        private async Task ReplyLoop(UdpFlow flow)
        {
            while (!_life.IsCancellationRequested)
            {
                try
                {
                    var reply = await flow.Outgoing.ReceiveAsync(_life.Token);
                    await _udp!.SendAsync(reply.Buffer, reply.Buffer.Length, flow.Remote);
                    flow.Touch();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_life.IsCancellationRequested)
                    {
                        break;
                    }
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        private void SweepIdleFlows()
        {
            lock (_flowGate)
            {
                if (_life.IsCancellationRequested)
                {
                    return; // teardown owns the flow table now
                }

                var now = DateTime.UtcNow;
                foreach (var (key, flow) in _flows)
                {
                    if (now - flow.LastSeen > _flowIdleTimeout && _flows.TryRemove(key, out var removed))
                    {
                        removed.Dispose(); // its ReplyLoop ends on the disposed socket
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _life.Cancel();
            _sweepTimer.Dispose();
            _tcp?.Stop();
            _udp?.Dispose();
            lock (_flowGate)
            {
                foreach (var flow in _flows.Values)
                {
                    flow.Dispose();
                }

                _flows.Clear();
            }

            try
            {
                await Task.WhenAll(_tcpLoop, _udpLoop).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException) { /* loops exit on their next cancelled await */ }
            catch (Exception) { /* loops end — nothing to propagate at teardown */ }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        private sealed class UdpFlow(UdpClient outgoing, IPEndPoint remote)
        {
            public readonly UdpClient Outgoing = outgoing;
            public readonly IPEndPoint Remote = remote;
            public DateTime LastSeen = DateTime.UtcNow;

            public void Touch() => LastSeen = DateTime.UtcNow;

            public void Dispose()
            {
                Outgoing.Dispose();
            }
        }
    }
}
