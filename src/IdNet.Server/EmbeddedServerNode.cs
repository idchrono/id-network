using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using IdNet.Server.Net; // ServerNodeIface — the node's host shape (NetConfig contract)

namespace IdNet.Server;

/// <summary>The embedded server node's own identity (plan server-embedded-exit-node step 2.2): a REAL member identity
/// (device <c>server</c>) registered through <see cref="ClientStore.EnsureClient"/>, with the KEYPAIR persisted here
/// so restarts and revocation recovery reuse the same node id and IP. This record is CREDENTIAL MATERIAL:
/// <see cref="NodeKeyHex"/> is that node's private key and this file (<c>&lt;data&gt;/server-node-key.json</c>) is its
/// only home on disk — never log it, hand nothing of it out. ToString() redacts the key deliberately (records print
/// every field by default), so an accidental <c>{identity}</c> interpolation cannot leak.</summary>
public sealed record ServerNodeIdentity(string NodeKeyHex, string ClientId, string Name)
{
    /// <summary>The wire identity: 16-byte fingerprint of this node's public half, lowercase hex — exactly what the
    /// clients store and presence lookups key on. Derived from the private key (one source of truth), never persisted
    /// separately.</summary>
    public string NodeIdHex => Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(NodeKeyHex)).Id);

    /// <summary>The public half in hex — what <see cref="ClientStore.EnsureClient"/> stores in the device record.
    /// Derived like <see cref="NodeIdHex"/> so the file keeps only the private key.</summary>
    public string PubKeyHex => KeyPair.FromPrivate(Convert.FromHexString(NodeKeyHex)).Public.ToHex();

    /// <summary>Redacted form: name + client id only, so logging/interpolation can never print the private node key. Equality is
    /// unaffected (records compare by value) — this overrides ToString() alone.</summary>
    public override string ToString() => $"{nameof(ServerNodeIdentity)} {{ {nameof(Name)} = {Name}, {nameof(ClientId)} = {ClientId} }}";

    // ---- bootstrap (plan server-embedded-exit-node step 2.2; wiring into Program.cs is step 2.3) -----------------------

    private const string FileName = "server-node-key.json";
    private const string BaseName = "server"; // the device name it asks for — suffixed once on collision, then persisted as won

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>Load or create the server node's identity (plan server-embedded-exit-node step 2.2). If
    /// <c>&lt;data&gt;/server-node-key.json</c> exists it is parsed and the device record is (re-)ensured through
    /// <see cref="ClientStore.EnsureClient"/> — the record usually survives in clients.json and comes back unchanged
    /// (same node id, same assigned IP); if the store lost it (a restored backup predating the device) the row is
    /// re-minted under the persisted name. Otherwise a fresh keypair is minted HERE (the server generates it, never a
    /// client) and registered as an active device. Name collision: an ACTIVE device already holding <c>server</c>
    /// retries ONCE as <c>server-&lt;8 hex&gt;</c>; whichever name wins is the one persisted, so restarts stay
    /// stable. A corrupt key file is NEVER overwritten — logged + degraded instead (remove it to re-register); that
    /// would orphan the device record whose key this was. Expected failures (collision exhausted, corrupt key file,
    /// store IO) return null with a reason on <paramref name="diag"/>; diag lines never carry key material.</summary>
    public static ServerNodeIdentity? TryLoadOrCreate(ClientStore clients, string dataDir, Action<string>? diag)
    {
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            var loaded = Load(path, diag); // reuse; null + reason on a corrupt file — never silently overwrite credential material
            if (loaded is null)
            {
                return null;
            }

            try
            {
                // Always re-ensure the record from the persisted keypair (revocation recovery): unchanged when the row
                // survived (the common case — restart, revoke+re-add), re-minted when the store lost it. No key-file
                // rewrite either way; the node id and therefore the server's IP lease stay stable.
                var entry = clients.EnsureClient(loaded.Name, loaded.NodeIdHex, loaded.PubKeyHex);
                diag?.Invoke($"[server-node] reusing device '{loaded.Name}' ({loaded.NodeIdHex}) from {FileName}");
                return loaded with { ClientId = entry.ClientId };
            }
            catch (ArgumentException ex)
            {
                diag?.Invoke($"[server-node] could not re-register '{loaded.Name}': {ex.Message} — remove {FileName} to re-register a fresh server node");
                return null;
            }
        }

        try
        {
            return Create(clients, dataDir, diag);
        }
        catch (Exception ex) // store IO, collision exhaustion, anything unexpected: the caller logs and runs without the node — bootstrap is never fatal at startup
        {
            diag?.Invoke($"[server-node] unavailable: could not register '{BaseName}': {ex.Message}");
            return null;
        }
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>First-run path: mint the keypair here (the server holds this node's key end to end), register it as an
    /// active device (retrying once with a suffixed name if an ACTIVE client holds ours), then persist the key. Throws
    /// on real failure — <see cref="TryLoadOrCreate"/> turns that into a logged disabled state.</summary>
    private static ServerNodeIdentity Create(ClientStore clients, string dataDir, Action<string>? diag)
    {
        var kp = KeyPair.Generate();
        var name = BaseName;
        ClientEntry entry;
        try
        {
            entry = clients.EnsureClient(name, Identity.Display(kp.Id), kp.Public.ToHex());
        }
        catch (ArgumentException) when (IsActiveDeviceNamed(clients, name)) // the one recoverable EnsureClient failure — retry once with a suffix (same keypair → same node id)
        {
            diag?.Invoke($"[server-node] an active device already holds the name '{name}' — registering under a suffixed self-name instead");
            name = $"{BaseName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}"; // 19 chars, DNS-safe; persisted below so restarts keep it
            entry = clients.EnsureClient(name, Identity.Display(kp.Id), kp.Public.ToHex());
        }

        var identity = new ServerNodeIdentity(kp.Private.ToHex(), entry.ClientId, name);
        Save(Path.Combine(dataDir, FileName), identity); // atomic 0600 write — the only place this private key lives on disk
        diag?.Invoke($"[server-node] registered device '{name}' ({identity.NodeIdHex}) as client {entry.ClientId}");
        return identity;
    }

    /// <summary>Restart path: read and reuse the keypair. A corrupt/unreadable file returns null with a reason instead
    /// of being overwritten — recreating the identity would orphan the device record whose key this was.</summary>
    private static ServerNodeIdentity? Load(string path, Action<string>? diag)
    {
        StoredFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            diag?.Invoke($"[server-node] '{FileName}' could not be read ({ex.Message}) — leaving it untouched; remove it to re-register a fresh server node");
            return null;
        }

        if (file is null || string.IsNullOrWhiteSpace(file.Name) || !IsNodeKeyHex(file.NodeKeyHex))
        {
            diag?.Invoke($"[server-node] '{FileName}' is malformed — leaving it untouched; remove it to re-register a fresh server node");
            return null;
        }

        return new ServerNodeIdentity(file.NodeKeyHex, "", file.Name); // ClientId re-resolved through EnsureClient above
    }

    /// <summary>Atomic credential write: tmp → chmod 0600 BEFORE the move, so there is never
    /// a world-readable window — then rename publishes it. Inside the data dir, so backups carry the keypair.</summary>
    private static void Save(string path, ServerNodeIdentity identity)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is { Length: > 0 })
        {
            Directory.CreateDirectory(dir); // the data dir normally exists; be defensive like KeyPair.Save
        }

        var json = JsonSerializer.Serialize(new StoredFile { NodeKeyHex = identity.NodeKeyHex, Name = identity.Name }, Json);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json + "\n");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 0600: a credential file — set before the move publishes it
        }

        File.Move(tmp, path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live identity
    }

    private static bool IsActiveDeviceNamed(ClientStore clients, string name) =>
        clients.GetClients().Any(r => !r.Revoked && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A 32-byte X25519 secret key in lowercase-or-uppercase hex — what KeyPair.Generate mints and what we persist.</summary>
    private static bool IsNodeKeyHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        try
        {
            return Convert.FromHexString(hex).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Mutable internal row: the JSON (de)serializer needs plain setters (ClientStore.Row pattern); camelCase via Json options.
    private sealed class StoredFile
    {
        public string NodeKeyHex { get; set; } = "";
        public string Name { get; set; } = BaseName;
    }
}

/// <summary>Lifecycle of the embedded server node as the status surface sees it (plan server-embedded-exit-node step 2.3):
/// disabled (never started / failed), starting (bootstrap + registration in flight), up (registered, overlay IP held,
/// and serving the mesh-bound surfaces).</summary>
public enum ServerNodeStatus { Disabled, Starting, Up }

/// <summary>The small thread-safe state holder step 2.3 renders — the embedded node's own state holder: status,
/// the assigned overlay IP once <see cref="ServerNodeStatus.Up"/>, and why a disabled node is disabled. Every transition
/// swaps all three fields under one gate; readers take an immutable snapshot via <see cref="Current"/>.</summary>
public sealed class ServerNodeState
{
    /// <summary>An immutable view of the holder — what step 2.3 serializes into its status surface.</summary>
    public sealed record View(ServerNodeStatus Status, IPAddress? OverlayIp, string? Reason);

    private readonly object _gate = new();
    private ServerNodeStatus _status = ServerNodeStatus.Disabled;
    private IPAddress? _overlayIp;
    private string? _reason;

    /// <summary>Current status (Disabled / Starting / Up).</summary>
    public ServerNodeStatus Status => Current.Status;

    /// <summary>The overlay IP while <see cref="ServerNodeStatus.Up"/>; null otherwise.</summary>
    public IPAddress? OverlayIp => Current.OverlayIp;

    /// <summary>Why the node is disabled (null unless <see cref="ServerNodeStatus.Disabled"/>).</summary>
    public string? Reason => Current.Reason;

    /// <summary>All three fields as one consistent snapshot — readers never see a torn transition.</summary>
    public View Current { get { lock (_gate) { return new(_status, _overlayIp, _reason); } } }

    internal void SetStarting() { lock (_gate) { _status = ServerNodeStatus.Starting; _overlayIp = null; _reason = null; } }
    internal void SetUp(IPAddress ip) { lock (_gate) { _status = ServerNodeStatus.Up; _overlayIp = ip; _reason = null; } }
    internal void SetDisabled(string reason) { lock (_gate) { _status = ServerNodeStatus.Disabled; _overlayIp = null; _reason = reason; } }
}

/// <summary>The server's own mesh member running INSIDE the coordination process (plan server-embedded-exit-node step 2.2):
/// a real <see cref="MeshNode"/> — device <c>server</c> with its own keypair and TUN — that registers against the
/// process's own <see cref="CoordinationServer"/> over loopback on the relay-only tcp data-link. Its overlay IP is the
/// address the web ui's mesh listener and the proxies bind. It is NOT the mesh's internet exit: the gateway role is never
/// advertised and no NAT is ever applied here — external <c>--exit-node</c> members are the mesh's exits. Launched
/// unconditionally from Program.cs Serve() — there is NO enable/disable path by plan decision. NEVER fatal: any failure
/// (no /dev/net/tun, refused join, registration timeout) degrades to a logged
/// <c>[server-node]</c> state and coordination keeps running untouched.</summary>
public sealed class EmbeddedServerNode : IAsyncDisposable
{
    /// <summary>Budget for the first registration — same 15 s overlay-IP wait the client engine uses (Engine.PumpAsync).</summary>
    private static readonly TimeSpan DefaultRegistrationTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The production tun name pattern — a distinct prefix from the client's "idnet%d" so the server node's
    /// device never collides with an idnet-client on the same host.</summary>
    private const string TunPattern = "idnetE%d";

    /// <summary>How often the overlay-IP watch rechecks — the client engine's discipline (Engine.PumpAsync polls every 5 s).</summary>
    private static readonly TimeSpan IpPollInterval = TimeSpan.FromSeconds(5);

    public ServerNodeState State { get; } = new();

    /// <summary>Raised by the overlay-IP watch AFTER a reassignment has been applied (state settled) —
    /// the web server's mesh listener follows it with a best-effort rebind (plan single-server-mesh-identity); the payload
    /// is the NEW address. Handlers run on the watch task and are isolated: a throwing handler is logged and skipped, the
    /// remaining handlers still run and the watch loop keeps polling either way.</summary>
    public event Action<IPAddress>? OverlayIpChanged;

    /// <summary>The server node's wire identity (node id hex) once its bootstrap holds the identity — null before that
    /// (bootstrap still in flight or failed). Presence lookups and tests key on it; volatile because bootstrap runs on
    /// its own task.</summary>
    public string? NodeIdHex => _nodeIdHex;
    private volatile string? _nodeIdHex;

    /// <summary>Completes once startup has settled either way (Up or Disabled) — it never faults, so awaiting is always safe. The
    /// overlay-IP watch keeps running on its own task after this; Program.cs fire-and-forgets Startup.</summary>
    public Task Startup => _startup ?? Task.CompletedTask;

    private readonly Action<LogLevel, string>? _log; // leveled lifecycle lines ([server-node]) — always on in production
    private readonly Action<string>? _nodeDiag;     // MeshNode's own event diag (the caller routes it to the debug level, like every other diag sink)
    private readonly Func<ITun> _createTun;
    private readonly bool _applyHostShape;          // false when the tun factory was overridden (tests): host routing is never touched then
    private readonly TimeSpan _registrationTimeout;
    private readonly CancellationTokenSource _cts = new();

    private Task? _startup;                         // assigned by Launch before it returns — Startup reads it after that point only
    private Task? _watch;                           // the overlay-IP reassignment loop (assigned once the node is up; cancelled via _cts)
    private volatile MeshNode? _node;               // set once constructed, disposed in DisposeAsync (MeshNode does not dispose the tun)
    private ITun? _tun;                             // owned from creation on: our device to close alongside the node
    private int _disposed;                          // 0/1 via Interlocked — Serve()'s finally and test teardown can both reach DisposeAsync

    private EmbeddedServerNode(Action<LogLevel, string>? log, Action<string>? nodeDiag, Func<ITun> createTun, bool applyHostShape, TimeSpan registrationTimeout)
    {
        _log = log; _nodeDiag = nodeDiag; _createTun = createTun; _applyHostShape = applyHostShape;
        _registrationTimeout = registrationTimeout;
    }

    /// <summary>Launches the server's own mesh node and returns immediately (bootstrap + registration run in background):
    /// load-or-create the identity through <see cref="ServerNodeIdentity.TryLoadOrCreate"/>, join our own server over loopback with <see cref="DataTransport.Tcp"/> — through the same
    /// Noise IK control session as every client (its own record + <paramref name="serverPub"/>, plan per-client-keys), then apply
    /// host shape once the overlay IP is up. Never throws: expected failures land as Disabled + a
    /// logged reason.</summary>
    /// <param name="serverPub">The server's static public key (server-key.json): the handshake key the node dials, exactly like a
    /// client config's <c>serverPubHex</c>.</param>
    /// <param name="log">Leveled lifecycle lines ([server-node]) — always on in production: up/IP reassigned Info, degradations Warn.
    /// The identity bootstrap's diag lines ride it at <see cref="LogLevel.Debug"/>.</param>
    /// <param name="nodeDiag">MeshNode's own event diag — the caller routes it to the debug level, like every other diag sink.</param>
    /// <param name="tunFactoryOverride">Test seam: supplies the tun instead of <c>LinuxTun("idnetE%d")</c> AND skips host
    /// shape entirely, so CI never touches host routing. Production passes null.</param>
    /// <param name="registrationTimeout">Test seam: shrinks the 15 s overlay-IP budget so refused/timeout cases settle
    /// fast; null = the engine's budget.</param>
    public static EmbeddedServerNode Launch(ClientStore clients, string dataDir, byte[] serverPub, int serverTcpPort, int serverUdpPort,
        Action<LogLevel, string>? log = null, Action<string>? nodeDiag = null,
        Func<ITun>? tunFactoryOverride = null, TimeSpan? registrationTimeout = null)
    {
        var applyHostShape = tunFactoryOverride is null;
        var runner = new EmbeddedServerNode(log, nodeDiag, tunFactoryOverride ?? DefaultTun, applyHostShape,
            registrationTimeout ?? DefaultRegistrationTimeout);
        runner._startup = Task.Run(() => runner.RunAsync(clients, dataDir, serverPub, serverTcpPort, serverUdpPort)); // RunAsync catches everything — no unobserved fault path
        return runner;
    }

    private static ITun DefaultTun() => new LinuxTun(TunPattern); // throws TunException without /dev/net/tun or CAP_NET_ADMIN → the disabled path below (AC: graceful degradation)

    /// <summary>The whole startup sequence — identity, tun, registration, host shape, then the
    /// overlay-IP watch. Any failure before "up" ends in <see cref="Disable"/>; this method never propagates anything
    /// to <see cref="_startup"/>.</summary>
    private async Task RunAsync(ClientStore clients, string dataDir, byte[] serverPub, int tcpPort, int udpPort)
    {
        State.SetStarting(); // observable while bootstrap + registration are in flight; a failure flips it back to Disabled with the reason
        try
        {
            var identity = ServerNodeIdentity.TryLoadOrCreate(clients, dataDir, _log is null ? null : m => _log(LogLevel.Debug, m)); // its own [server-node] lines are a diag channel → Debug; null on expected failures (corrupt file, names exhausted) — never throws
            if (identity is null)
            {
                Disable("could not load or create the server node identity — see the '[server-node]' debug lines above");
                return;
            }

            _nodeIdHex = identity.NodeIdHex; // published before any registration: presence lookups and tests key on it

            var tun = _createTun(); // production: LinuxTun — a TunException here (no /dev/net/tun, no CAP_NET_ADMIN) is THE degradation case: logged disabled state below, server keeps serving
            _tun = tun;             // owned from creation on: MeshNode never disposes the ITun it was handed

            var node = new MeshNode(KeyPair.FromPrivate(Convert.FromHexString(identity.NodeKeyHex)), serverPub, tun, new MeshNode.Options(
                ServerControlTcp: new IPEndPoint(IPAddress.Loopback, tcpPort), // our own CoordinationServer over loopback — the same sealed IK control session as every client (there is no plain control mode)
                ServerUdp: new IPEndPoint(IPAddress.Loopback, udpPort),        // unused while the tcp data-link holds; WhoAmI probing stays silent on this transport (MeshNode.WhoAmILoopAsync skips it under Tcp)
                Transport: DataTransport.Tcp,                                  // frames ride the data-link to our own server, which relays them like every other member's (the data plane is relay-only) — no UDP presence on loopback
                FullTunnel: false,                                             // never a default route from here: this node hosts the mesh-bound surfaces, it never routes the host's own traffic through the tunnel
                NetworkId: NetworkInfo.DefaultNetworkId, Name: identity.Name, Diag: _nodeDiag));
            _node = node;

            // The Engine.PumpAsync pattern: surface the REAL registration fault instead of letting it masquerade as an overlay-IP timeout. OverlayIp is set by ApplyRegistration during StartAsync.
            var startTask = node.StartAsync(_cts.Token);
            var ipWait = NetConfig.WaitForOverlayIpAsync(() => node.OverlayIp, _registrationTimeout); // the same "registered" signal clients poll for
            if (await Task.WhenAny(startTask, ipWait).ConfigureAwait(false) == startTask && startTask.IsFaulted)
            {
                var reason = FailureReason(startTask); // null when the fault was our own cancellation — a graceful stop, not an error
                if (reason is not null)
                {
                    Disable(reason);
                    return;
                }
            }

            var ip = _cts.IsCancellationRequested ? null : await ipWait.ConfigureAwait(false); // registered (ip set), budget expired (null), or stopped before that
            if (_cts.IsCancellationRequested && ip is null) { Disable("stopped before registration completed"); return; }
            if (ip is null) { Disable($"no overlay IP within {(int)_registrationTimeout.TotalSeconds} s — our own server refused the join or did not answer on loopback"); return; }

            // Host shape: address + aggregate overlay-subnet route ONLY (ServerNodeIface.Configure → NetConfig.ConfigureInterface):
            // no default route, no DNS, no iptables anywhere near it. Skipped entirely when the tun factory was overridden so
            // tests never touch host routing; production is Linux-only anyway. This is the whole host side effect — the node
            // is NOT an internet exit: no gateway advertisement, no NAT (external --exit-node members are the mesh's exits).
            if (_applyHostShape && OperatingSystem.IsLinux())
            {
                ServerNodeIface.Configure(tun.Name, ip, node.OverlaySubnet);
            }

            // Client Engine's IP-reassignment discipline: a server restart resets its IP allocator, so a later registration
            // may hand out a NEW overlay IP. The watch below re-applies the host shape and raises OverlayIpChanged so the
            // web mesh listener follows the reassignment —
            // it lives for the node's lifetime on its own task (Startup settles first, dispose cancels the watch via _cts).
            State.SetUp(ip); // the status surface (step 2.3) reads this
            _log?.Invoke(LogLevel.Info, $"[server-node] server node up at {ip}");
            _watch = Task.Run(() => WatchIpAsync(node, tun, ip), _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // graceful stop mid-bootstrap (DisposeAsync cancelled us) — leave the state as-is; DisposeAsync is on it
        }
        catch (Exception ex) // ANY failure — no tun, refused join, corrupt key, store trouble: a logged disabled state, never fatal to the coordination process (AC)
        {
            Disable(ex.Message.Length > 0 ? ex.Message : ex.GetType().Name);
        }
    }

    /// <summary>The Engine.PumpAsync watch loop: every <see cref="IpPollInterval"/> recheck the assigned IP; on a
    /// reassignment re-apply the host shape and raise <see cref="OverlayIpChanged"/> (the web mesh
    /// listener's hook). Exits when cancelled. Never sets Disabled: a live
    /// session with a moved IP is a reconfiguration, not a loss of service.</summary>
    private async Task WatchIpAsync(MeshNode node, ITun tun, IPAddress configuredIp)
    {
        var configured = configuredIp; // the discipline's baseline (Engine's s.ConfiguredIp): refreshed after every successful apply, so a settled address stops re-firing the branch
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                try { await Task.Delay(IpPollInterval, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                var cur = node.OverlayIp;
                if (cur is null || cur.Equals(configured))
                {
                    continue;
                }

                try
                {
                    if (_applyHostShape && OperatingSystem.IsLinux())
                    {
                        ServerNodeIface.Configure(tun.Name, cur, node.OverlaySubnet);
                    }

                    State.SetUp(cur);
                    _log?.Invoke(LogLevel.Info, $"[server-node] overlay IP reassigned: {tun.Name} = {cur}/{NetConfig.Prefix(node.OverlaySubnet)}");

                    RaiseOverlayIpChanged(cur); // the web mesh listener follows the reassignment (best-effort — see the event)
                    configured = cur; // baseline refresh, Engine.ConfiguredIp discipline — the next poll compares against the APPLIED address (a failed apply above skips this, so it retries)
                }
                catch (Exception e)
                {
                    _log?.Invoke(LogLevel.Warn, $"[server-node] could not apply the new overlay IP {cur}: {e.Message}");
                }
            }
        }
        catch (Exception ex) { _log?.Invoke(LogLevel.Warn, $"[server-node] ip watch stopped: {ex.Message}"); } // the node itself keeps running — a dead watch must not take the node down silently though, hence the line
    }

    /// <summary>Best-effort raise of <see cref="OverlayIpChanged"/> with per-subscriber isolation: a throwing handler is
    /// logged and skipped (the mesh listener keeps its last bind), the remaining handlers still run, and the watch loop
    /// keeps polling either way.</summary>
    private void RaiseOverlayIpChanged(IPAddress ip)
    {
        var handlers = OverlayIpChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<IPAddress> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(ip);
            }
            catch (Exception ex)
            {
                _log?.Invoke(LogLevel.Warn, $"[server-node] overlay-ip change handler failed: {ex.Message} — ignored (the mesh listener keeps its last bind)");
            }
        }
    }

    private void Disable(string reason)
    {
        State.SetDisabled(reason);
        _log?.Invoke(LogLevel.Warn, $"[server-node] embedded server node unavailable — {reason}");
    }

    /// <summary>The real registration fault from a faulted StartAsync task — its root exception's message, so the disabled
    /// reason says WHY (rejection reason, server silence, socket error) instead of a generic timeout. Null when every
    /// inner exception was our own cancellation (Engine.FailureReason idiom).</summary>
    private static string? FailureReason(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException)?.Message;

    /// <summary>Stops the server node with the process (Program.cs Serve()'s shutdown path, alongside web/server):
    /// cancel the watch + registration loops, wait for startup to settle, close control + data-link sockets and close
    /// our tun device. Idempotent; best-effort all the way down.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return; // idempotent — Serve()'s finally plus test teardown can both land here
        }

        _cts.Cancel();
        try { await Startup.ConfigureAwait(false); } catch { /* startup failures already landed as a disabled state */ }
        try { if (_watch is { } w) { await w.ConfigureAwait(false); } } catch { /* the watch never faults out of itself */ }
        var node = _node;   // visible after the awaits: written by RunAsync, which has settled — happens-before via the tasks
        if (node is not null)
        {
            try { await node.DisposeAsync().ConfigureAwait(false); } catch { /* closing on the way down — nothing left to do about it */ } // closes control socket → server sees us leave cleanly
        }

        var tun = _tun;     // ours, never MeshNode's: close it here or the kernel device leaks until process exit
        try { tun?.Dispose(); } catch { /* best effort */ }
        _cts.Dispose();
    }
}
