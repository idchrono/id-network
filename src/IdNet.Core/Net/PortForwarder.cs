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
    private static readonly TimeSpan FlowIdleTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<IReadOnlyList<PortForwardRule>> _rules;
    private readonly Func<IPAddress?> _bindIp;
    private readonly Action<string> _diag;
    private readonly bool _allowLoopbackTests;
    private readonly object _gate = new();
    private readonly Dictionary<string, RuleState> _applied = [];
    private IPAddress? _lastBindIp;
    private bool _disposed;

    /// <summary>Sets up the relay sources: rules are read LIVE at every <see cref="Apply"/> (store mutations between
    /// applies must be seen next apply), <paramref name="bindIp"/> is the session's current overlay IP (null = not
    /// connected), <paramref name="diag"/> receives log lines (wired to AppLog-style sinks by callers). The test flag
    /// skips the overlay-space source check so tests can run on 127.0.0.1.</summary>
    public PortForwarder(Func<IReadOnlyList<PortForwardRule>> rules, Func<IPAddress?> bindIp, Action<string> diag, bool allowLoopbackTests = false)
    {
        _rules = rules;
        _bindIp = bindIp;
        _diag = diag;
        _allowLoopbackTests = allowLoopbackTests;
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
                    _applied[rule.Id] = RuleState.Start(rule, ip, _diag, _allowLoopbackTests);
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
        private readonly TcpListener? _tcp;
        private readonly UdpClient? _udp;
        private readonly CancellationTokenSource _life = new();
        private readonly Task _tcpLoop;
        private readonly Task _udpLoop;
        private readonly ConcurrentDictionary<IPEndPoint, UdpFlow> _flows = [];
        private readonly ConcurrentQueue<Task> _connections = [];
        private int _connectionCount;
        private DateTime _lastFlowSweep = DateTime.UtcNow;

        private RuleState(PortForwardRule rule, IPAddress bindIp, Action<string> diag, bool allowLoopbackTests)
        {
            _rule = rule;
            _bindIp = bindIp;
            _diag = diag;
            _allowLoopbackTests = allowLoopbackTests;
            var target = IPAddress.Parse(rule.TargetIp);
            _tcp = new TcpListener(new IPEndPoint(bindIp, rule.ListenPort));
            _tcp.Start();
            _udp = new UdpClient(new IPEndPoint(bindIp, rule.ListenPort));
            _tcpLoop = TcpLoop(target);
            _udpLoop = UdpLoop(target);
        }

        public PortForwardRule Rule => _rule;

        public static RuleState Start(PortForwardRule rule, IPAddress bindIp, Action<string> diag, bool allowLoopbackTests)
        {
            var state = new RuleState(rule, bindIp, diag, allowLoopbackTests);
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
                var aToB = client.GetStream().CopyToAsync(upstream.GetStream(), link.Token);
                var bToA = upstream.GetStream().CopyToAsync(client.GetStream(), link.Token);
                await Task.WhenAny(aToB, bToA); // one side closing ends the pair
            }
            catch (Exception) { /* relay ended — cleanup below */ }
            finally
            {
                client.Dispose();
                upstream?.Dispose();
                Interlocked.Decrement(ref _connectionCount);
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

                SweepIdleFlows();
            }
        }

        private void HandleDatagram(UdpReceiveResult received, IPAddress target)
        {
            if (!_allowLoopbackTests && !IsOverlaySource(received.RemoteEndPoint.Address))
            {
                return; // non-mesh source — dropped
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
            var now = DateTime.UtcNow;
            if (now - _lastFlowSweep < TimeSpan.FromSeconds(1))
            {
                return;
            }

            _lastFlowSweep = now;
            foreach (var (key, flow) in _flows)
            {
                if (now - flow.LastSeen > FlowIdleTimeout)
                {
                    if (_flows.TryRemove(key, out var removed))
                    {
                        removed.Dispose();
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _life.Cancel();
            _tcp?.Stop();
            _udp?.Dispose();
            foreach (var flow in _flows.Values)
            {
                flow.Dispose();
            }

            _flows.Clear();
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
