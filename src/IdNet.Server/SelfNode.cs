using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Server;

/// <summary>The server's OWN node identity (plan server-mesh-web-ui): the process that coordinates the mesh joins it as a
/// regular member — device <c>idnet-server</c> in the base network, with its own X25519 node key so peers can reach the admin
/// UI over an overlay IP. This record is CREDENTIAL MATERIAL: <see cref="NodeKeyHex"/> is that node's private key and this file
/// (<c>&lt;data&gt;/server-node.json</c>) is its only home on disk — never log it, hand nothing of it out. ToString() redacts the
/// key deliberately (records print every field by default), so an accidental <c>{identity}</c> interpolation cannot leak.</summary>
public sealed record SelfIdentity(string NodeKeyHex, string ClientId, string Name)
{
    /// <summary>The wire identity: 16-byte fingerprint of this node's public half, lowercase hex — exactly what the clients store
    /// and presence lookups key on. Derived from the private key (one source of truth), never persisted separately.</summary>
    public string NodeIdHex => Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(NodeKeyHex)).Id);

    /// <summary>Redacted form: name + client id only, so logging/interpolation can never print the private node key. Equality is
    /// unaffected (records compare by value) — this overrides ToString() alone.</summary>
    public override string ToString() => $"{nameof(SelfIdentity)} {{ {nameof(Name)} = {Name}, {nameof(ClientId)} = {ClientId} }}";

    // ---- bootstrap (plan server-mesh-web-ui task 01; wiring into Program.cs is task 02) -------------------------------

    private const string FileName = "server-node.json";
    private const string BaseName = "idnet-server";   // the device name it asks for — suffixed once on collision, then persisted as won
    internal const string BaseNetworkId = "default";   // presence only in the base network (settled decision, phase 1) — shared with the task-02 wiring below
    private const string LoopbackHost = "127.0.0.1";  // self-registration dials its own control port over loopback

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>Load or create the server's own identity (plan server-mesh-web-ui task 01). If <c>&lt;data&gt;/server-node.json</c>
    /// exists it is parsed and reused verbatim — same node id across restarts. Otherwise a device record named <c>idnet-server</c>
    /// is minted in the base network through <see cref="IClientAdmin.CreateClient"/> (the X25519 keypair comes from there, never
    /// generated here) and its private key + client id are persisted to that file — 0600 on POSIX via tmp+chmod+move, like every
    /// other credential store in this codebase. Name collision: an ACTIVE device already holding <c>idnet-server</c> retries ONCE
    /// as <c>idnet-server-&lt;8 hex&gt;</c>; whichever name wins is the one persisted, so restarts stay stable — and if even that
    /// fails it gives up. Expected failures (collision exhausted, corrupt key file, unknown network) return null with a reason on
    /// <paramref name="diag"/> for the caller to log; diag lines never carry key material.</summary>
    public static SelfIdentity? TryLoadOrCreate(ClientStore clients, string dataDir, Action<string>? diag)
    {
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            return Load(path, diag); // reuse; null + reason on a corrupt file — never silently overwrite credential material
        }

        try
        {
            return Create(clients, dataDir, diag);
        }
        catch (Exception ex) // unknown network, store IO, anything unexpected: the caller logs and runs without a self-node — bootstrap is never fatal at startup
        {
            diag?.Invoke($"[self-node] unavailable: could not register '{BaseName}': {ex.Message}");
            return null;
        }
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>First-run path: mint the device record (retrying once with a suffixed name if an ACTIVE client holds ours), then
    /// persist its key. Throws on real failure — <see cref="TryLoadOrCreate"/> turns that into a logged disabled state.</summary>
    private static SelfIdentity Create(ClientStore clients, string dataDir, Action<string>? diag)
    {
        var name = BaseName;
        ClientConfig cfg;
        try
        {
            cfg = clients.CreateClient(BaseNetworkId, name, stealth: false, serverHost: LoopbackHost);
        }
        catch (ArgumentException) when (IsActiveDeviceNamed(clients, name)) // the one recoverable CreateClient failure — retry once with a suffix
        {
            diag?.Invoke($"[self-node] an active device already holds the name '{name}' — registering under a suffixed self-name instead");
            name = $"{BaseName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}"; // 21 chars, DNS-safe; persisted below so restarts keep it
            cfg = clients.CreateClient(BaseNetworkId, name, stealth: false, serverHost: LoopbackHost);
        }

        var identity = new SelfIdentity(cfg.NodeKeyHex, cfg.ClientId, name);
        Save(Path.Combine(dataDir, FileName), identity); // atomic 0600 write — the only place this private key lives on disk
        diag?.Invoke($"[self-node] registered device '{name}' ({identity.NodeIdHex}) as client {cfg.ClientId}");
        return identity;
    }

    /// <summary>Restart path: read and reuse. A corrupt/unreadable file returns null with a reason instead of being overwritten —
    /// recreating the identity would orphan the device record whose key this was.</summary>
    private static SelfIdentity? Load(string path, Action<string>? diag)
    {
        StoredFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            diag?.Invoke($"[self-node] '{FileName}' could not be read ({ex.Message}) — leaving it untouched; remove it to re-register a fresh self-node");
            return null;
        }

        if (file is null || string.IsNullOrWhiteSpace(file.ClientId) || !IsNodeKeyHex(file.NodeKeyHex))
        {
            diag?.Invoke($"[self-node] '{FileName}' is malformed — leaving it untouched; remove it to re-register a fresh self-node");
            return null;
        }

        var identity = new SelfIdentity(file.NodeKeyHex, file.ClientId, string.IsNullOrWhiteSpace(file.Name) ? BaseName : file.Name);
        diag?.Invoke($"[self-node] reusing device '{identity.Name}' ({identity.NodeIdHex}) from {FileName}");
        return identity;
    }

    /// <summary>Atomic credential write (the ClientStore.PersistLocked + BackupService.CreateNow idiom): tmp → chmod 0600 BEFORE the
    /// move, so there is never a world-readable window — then rename publishes it.</summary>
    private static void Save(string path, SelfIdentity identity)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir.Length > 0)
        {
            Directory.CreateDirectory(dir); // the data dir normally exists; be defensive like KeyPair.Save
        }

        var json = JsonSerializer.Serialize(new StoredFile { NodeKeyHex = identity.NodeKeyHex, ClientId = identity.ClientId, Name = identity.Name }, Json);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json + "\n");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 0600: a credential file — set before the move publishes it
        }

        File.Move(tmp, path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live identity
    }

    private static bool IsActiveDeviceNamed(ClientStore clients, string name) =>
        clients.GetClients(BaseNetworkId).Any(r => !r.Revoked && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A 32-byte X25519 secret key in lowercase-or-uppercase hex (what CreateClient mints and what we persist).</summary>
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
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = BaseName;
    }
}

/// <summary>Lifecycle of the embedded self-node as the web UI sees it (plan server-mesh-web-ui task 02): disabled (never started / failed),
/// starting (bootstrap + registration in flight), up (registered, overlay IP held).</summary>
public enum SelfNodeStatus { Disabled, Starting, Up }

/// <summary>The small thread-safe state holder task 03 renders: status, the assigned overlay IP once <see cref="SelfNodeStatus.Up"/>, and why a
/// disabled node is disabled. Every transition swaps all three fields under one gate; readers take an immutable snapshot via <see cref="Current"/>.</summary>
public sealed class SelfNodeState
{
    /// <summary>An immutable view of the holder — what task 03 serializes into its status endpoint.</summary>
    public sealed record View(SelfNodeStatus Status, IPAddress? OverlayIp, string? Reason);

    private readonly object _gate = new();
    private SelfNodeStatus _status = SelfNodeStatus.Disabled;
    private IPAddress? _overlayIp;
    private string? _reason;

    /// <summary>Current status (Disabled / Starting / Up).</summary>
    public SelfNodeStatus Status => Current.Status;

    /// <summary>The overlay IP while <see cref="SelfNodeStatus.Up"/>; null otherwise.</summary>
    public IPAddress? OverlayIp => Current.OverlayIp;

    /// <summary>Why the node is disabled (null unless <see cref="SelfNodeStatus.Disabled"/>).</summary>
    public string? Reason => Current.Reason;

    /// <summary>All three fields as one consistent snapshot — readers never see a torn transition.</summary>
    public View Current { get { lock (_gate) { return new(_status, _overlayIp, _reason); } } }

    internal void SetStarting() { lock (_gate) { _status = SelfNodeStatus.Starting; _overlayIp = null; _reason = null; } }
    internal void SetUp(IPAddress ip) { lock (_gate) { _status = SelfNodeStatus.Up; _overlayIp = ip; _reason = null; } }
    internal void SetDisabled(string reason) { lock (_gate) { _status = SelfNodeStatus.Disabled; _overlayIp = null; _reason = reason; } }
}

/// <summary>The server's own mesh node running inside the coordination process (plan server-mesh-web-ui task 02): it registers as device
/// <c>idnet-server</c> in the base network against its OWN <see cref="CoordinationServer"/> over loopback on the relay-only tcp data-link, so every peer can reach
/// the admin UI at http://&lt;overlay-ip&gt;:8787. Launched once from Program.cs Serve() after server.Start(); NEVER fatal — any failure (no /dev/net/tun,
/// refused join, timeout) ends in a logged <c>[mesh-ui] self-node unavailable</c> disabled state and coordination keeps running untouched.</summary>
public sealed class SelfMeshNode : IAsyncDisposable
{
    /// <summary>Budget for the first registration — same 15 s overlay-IP wait the client engine uses (Engine.PumpAsync).</summary>
    private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The production tun name pattern — deliberately a distinct prefix from the client's "idnet%d" so an idnet-client on the same host never collides with our device.</summary>
    private const string TunPattern = "idnetS%d";

    public SelfNodeState State { get; } = new();

    /// <summary>Completes once startup has settled either way (Up or Disabled) — it never faults, so awaiting is always safe. Program.cs fire-and-forgets this.</summary>
    public Task Startup => _startup ?? Task.CompletedTask;

    private readonly Action<string>? _log;          // lifecycle lines ([mesh-ui] / [self-node]) — always on in production
    private readonly Action<string>? _nodeDiag;     // MeshNode's own event diag (verbose-gated by the caller, like every other [diag] sink)
    private readonly Func<ITun> _createTun;
    private readonly bool _applyHostShape;          // false when the tun factory was overridden (tests): host routing is never touched then
    private readonly CancellationTokenSource _cts = new();

    private Task? _startup;                         // assigned by Launch before it returns — Startup reads it after that point only
    private volatile MeshNode? _node;               // set once constructed, disposed in DisposeAsync (MeshNode does not dispose the tun)
    private ITun? _tun;                             // owned from creation on: our device to close alongside the node
    private int _disposed;                          // 0/1 via Interlocked — Serve()'s finally and test teardown can both reach DisposeAsync

    /// <summary>Launches the embedded self-node and returns immediately (registration runs in background): load-or-create identity (task 01), take the default network's PSK
    /// from the networks store (the same source ClientStore stamps into every client config — Program.cs wiring), then join our own server over loopback with
    /// <see cref="DataTransport.Tcp"/>. Never throws: expected failures land as Disabled + a logged reason.</summary>
    /// <param name="tunFactoryOverride">Test seam: supplies the tun instead of <c>LinuxTun("idnetS%d")</c> AND skips host net config (address/route) entirely, so CI never touches host routing. Production passes null.</param>
    public static SelfMeshNode Launch(ClientStore clients, string dataDir, NetworkStore networks, int serverTcpPort, int serverUdpPort, Action<string>? log = null, Action<string>? nodeDiag = null, Func<ITun>? tunFactoryOverride = null)
    {
        var runner = new SelfMeshNode(log, nodeDiag, tunFactoryOverride ?? DefaultTun, applyHostShape: tunFactoryOverride is null);
        runner._startup = Task.Run(() => runner.RunAsync(clients, dataDir, networks, serverTcpPort, serverUdpPort)); // RunAsync catches everything — no unobserved fault path
        return runner;
    }

    private SelfMeshNode(Action<string>? log, Action<string>? nodeDiag, Func<ITun> createTun, bool applyHostShape)
    {
        _log = log; _nodeDiag = nodeDiag; _createTun = createTun; _applyHostShape = applyHostShape;
    }

    private static ITun DefaultTun() => new LinuxTun(TunPattern); // throws TunException without /dev/net/tun or CAP_NET_ADMIN → the disabled path below (AC: graceful degradation)

    /// <summary>The whole startup sequence — identity, PSK, tun, registration, host shape. Any failure ends in
    /// <see cref="Disable"/>; this method never propagates anything to <see cref="_startup"/>.</summary>
    private async Task RunAsync(ClientStore clients, string dataDir, NetworkStore networks, int tcpPort, int udpPort)
    {
        State.SetStarting(); // observable while bootstrap + registration are in flight; a failure flips it back to Disabled with the reason
        try
        {
            var identity = SelfIdentity.TryLoadOrCreate(clients, dataDir, _log); // logs its own [self-node] lines; null on expected failures (corrupt file, names exhausted) — never throws
            if (identity is null)
            {
                Disable("could not load or create the server node identity — see '[self-node]' lines above");
                return;
            }

            var psk = networks.Snapshot().FirstOrDefault(n => n.Id == SelfIdentity.BaseNetworkId)?.Psk; // same source ClientStore resolves for every config (Program.cs)
            if (psk is null || psk.Length == 0)
            {
                Disable($"network '{SelfIdentity.BaseNetworkId}' not found in the networks store");
                return;
            }

            var tun = _createTun(); // production: LinuxTun — a TunException here (no /dev/net/tun, no CAP_NET_ADMIN) is THE degradation case: logged disabled state below, server keeps serving
            _tun = tun;              // owned from creation on: MeshNode never disposes the ITun it was handed

            var node = new MeshNode(KeyPair.FromPrivate(Convert.FromHexString(identity.NodeKeyHex)), psk, tun, new MeshNode.Options(
                ServerControlTcp: new IPEndPoint(IPAddress.Loopback, tcpPort), // our own CoordinationServer over plain loopback (stealth off — fine on-host)
                ServerUdp: new IPEndPoint(IPAddress.Loopback, udpPort),        // unused while the tcp data-link holds; WhoAmI probing stays silent on this transport (MeshNode.WhoAmILoopAsync skips it under Tcp)
                Transport: DataTransport.Tcp,                                  // relay-only frames through our own server — no UDP plane for the self-node (plan decision)
                FullTunnel: false,                                             // never a default route / DNS from here
                NetworkId: SelfIdentity.BaseNetworkId, Name: identity.Name, Diag: _nodeDiag));
            _node = node;

            // The Engine.PumpAsync pattern: surface the REAL registration fault instead of letting it masquerade as an overlay-IP timeout. OverlayIp is set by ApplyRegistration during StartAsync.
            var startTask = node.StartAsync(_cts.Token);
            var ipWait = NetConfig.WaitForOverlayIpAsync(() => node.OverlayIp, RegistrationTimeout); // the same "registered" signal clients poll for
            if (await Task.WhenAny(startTask, ipWait).ConfigureAwait(false) == startTask)
            {
                await startTask.ConfigureAwait(false);
            }

            var ip = await ipWait.ConfigureAwait(false); // here: registered (ip set), or the 15 s budget expired without one (null)
            if (_cts.IsCancellationRequested && ip is null) { Disable("stopped before registration completed"); return; }
            if (ip is null) { Disable($"no overlay IP within {(int)RegistrationTimeout.TotalSeconds} s — our own server refused the join or did not answer on loopback"); return; }

            // Host shape: address + aggregate overlay-subnet route ONLY. NetConfig.ConfigureInterface does exactly that on Linux
            // (addr add / link set up mtu / route replace <subnet> dev — src/IdNet.Core/Net/NetConfig.cs): no default route, no DNS, no iptables anywhere near it. Skipped entirely when the tun factory was overridden so tests never touch host routing; production is Linux-only anyway.
            if (_applyHostShape && OperatingSystem.IsLinux())
            {
                NetConfig.ConfigureInterface(tun.Name, ip, node.OverlaySubnet);
            }

            State.SetUp(ip); // task 03 reads this to bind the mesh listener + render the URL card
            _log?.Invoke($"[mesh-ui] server node up at {ip}");
        }
        catch (Exception ex) // ANY failure — no tun, refused join, corrupt key, shutdown race: a logged disabled state, never fatal to the coordination process (AC)
        {
            Disable(ex.Message.Length > 0 ? ex.Message : ex.GetType().Name);
        }
    }

    private void Disable(string reason)
    {
        State.SetDisabled(reason);
        _log?.Invoke($"[mesh-ui] self-node unavailable — {reason}");
    }

    /// <summary>Stops the node with the process (Program.cs Serve()'s shutdown path, alongside web/server): cancel its loops, wait for startup to settle
    /// (bounded by RegistrationTimeout), close control + data-link sockets and our tun device. Idempotent; best-effort all the way down.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return; // idempotent — Serve()'s finally plus test teardown can both land here
        }

        _cts.Cancel();
        try { await Startup.ConfigureAwait(false); } catch { /* startup failures already landed as a disabled state */ }
        var node = _node;   // visible after the await: written by RunAsync, which just completed (or was cancelled) — happens-before via the task
        if (node is not null)
        {
            try { await node.DisposeAsync().ConfigureAwait(false); } catch { /* closing on the way down — nothing left to do about it */ } // closes control socket → server sees us leave cleanly
        }

        var tun = _tun;     // ours, never MeshNode's: close it here or the kernel device leaks until process exit
        try { tun?.Dispose(); } catch { /* best effort */ }
        _cts.Dispose();
    }
}
