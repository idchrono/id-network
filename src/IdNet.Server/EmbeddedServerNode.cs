using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Install;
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

    /// <summary>Secret write through the shared writer (#211): the file is BORN 0600 (stale tmp deleted, FileMode.CreateNew with UnixCreateMode,
    /// atomic move publishes it) — the old write-at-umask-then-chmod order left a world-readable window for this private key,
    /// and its IsLinux/IsMacOS guard silently skipped Android. Inside the data dir, so backups carry the keypair.</summary>
    private static void Save(string path, ServerNodeIdentity identity)
    {
        var json = JsonSerializer.Serialize(new StoredFile { NodeKeyHex = identity.NodeKeyHex, Name = identity.Name }, Json);
        ServiceFiles.WriteSecretFile(path, json + "\n");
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
/// disabled (never started, failed — or a join attempt failed: between retries the state stays disabled carrying the
/// LAST failure's reason, #433), starting (bootstrap + registration in flight), up (registered, overlay IP held,
/// and serving the mesh-bound surfaces).</summary>
public enum ServerNodeStatus { Disabled, Starting, Up }

/// <summary>The small thread-safe state holder step 2.3 renders — the embedded node's own state holder: status,
/// the assigned overlay IP once <see cref="ServerNodeStatus.Up"/>, why a disabled node is disabled, and the outcome of the
/// exit-NAT setup (null until that step ran). Every transition swaps the fields under one gate; readers take an immutable
/// snapshot via <see cref="Current"/>.</summary>
public sealed class ServerNodeState
{
    /// <summary>The exit-NAT setup outcome: <c>Ok</c> with no reason on success; <c>Ok = false</c> plus the failure reason
    /// when forwarding/MASQUERADE could not be installed. The node stays Up either way — broken egress, never a broken node.</summary>
    public sealed record ExitNatOutcome(bool Ok, string? Reason);

    /// <summary>An immutable view of the holder — what step 2.3 serializes into its status surface.</summary>
    public sealed record View(ServerNodeStatus Status, IPAddress? OverlayIp, string? Reason, ExitNatOutcome? ExitNat = null);

    private readonly object _gate = new();
    private ServerNodeStatus _status = ServerNodeStatus.Disabled;
    private IPAddress? _overlayIp;
    private string? _reason;
    private ExitNatOutcome? _exitNat;

    /// <summary>Current status (Disabled / Starting / Up).</summary>
    public ServerNodeStatus Status => Current.Status;

    /// <summary>The overlay IP while <see cref="ServerNodeStatus.Up"/>; null otherwise.</summary>
    public IPAddress? OverlayIp => Current.OverlayIp;

    /// <summary>Why the node is disabled (null unless <see cref="ServerNodeStatus.Disabled"/>).</summary>
    public string? Reason => Current.Reason;

    /// <summary>The exit-NAT setup outcome — null until the step ran (still starting, a failed earlier step, a disabled node,
    /// a non-Linux host, or a test that supplied a tun override and therefore no NAT seam).</summary>
    public ExitNatOutcome? ExitNat => Current.ExitNat;

    /// <summary>All fields as one consistent snapshot — readers never see a torn transition.</summary>
    public View Current { get { lock (_gate) { return new(_status, _overlayIp, _reason, _exitNat); } } }

    internal void SetStarting() { lock (_gate) { _status = ServerNodeStatus.Starting; _overlayIp = null; _reason = null; _exitNat = null; } }
    internal void SetUp(IPAddress ip) { lock (_gate) { _status = ServerNodeStatus.Up; _overlayIp = ip; _reason = null; } }
    internal void SetDisabled(string reason) { lock (_gate) { _status = ServerNodeStatus.Disabled; _overlayIp = null; _reason = reason; _exitNat = null; } }
    internal void SetExitNat(bool ok, string? reason) { lock (_gate) { _exitNat = new(ok, reason); } }
}

/// <summary>The KERNEL's answer on the exit-NAT setup (#334): whether forwarding is really on and whether
/// <see cref="ExitNode.SetupNat"/>'s two chains are really present, with the probe's verdict sentence as
/// <see cref="Detail"/>. Read back AFTER the setup call because the setup itself never reports a host failure — every
/// sysctl/iptables spawn it makes is best-effort (<c>RunQuiet</c> swallows a lost CAP_NET_ADMIN, a missing iptables or a
/// wedged xtables lock) — so this evidence, not the absence of a throw, is what backs
/// <see cref="ServerNodeState.ExitNatOutcome"/>.</summary>
public sealed record ExitNatEvidence(bool IpForwardOn, bool NatChainPresent, bool FilterChainPresent, string Detail)
{
    /// <summary>Forwarding on AND both chains installed — the only state in which egress works.</summary>
    public bool Ok => IpForwardOn && NatChainPresent && FilterChainPresent;
}

/// <summary>The server's own mesh member running INSIDE the coordination process (plan server-embedded-exit-node step 2.2):
/// a real <see cref="MeshNode"/> — device <c>server</c> with its own keypair and TUN — that registers against the
/// process's own <see cref="CoordinationServer"/> over loopback on the relay-only tcp data-link. Its overlay IP is the
/// address the web ui's mesh listener binds. It is the mesh's built-in internet exit: the gateway claim is ALWAYS advertised
/// (<see cref="MeshNode.Options.AdvertiseGateway"/>), and the effective role is claim &amp;&amp; approval (#213) — the operator
/// approves the <c>server</c> device record, and the node therefore stays a plain member until then. It never routes its own
/// host's traffic (<see cref="MeshNode.Options.FullTunnel"/> stays false); it forwards full-tunnel members' packets and the
/// exit NAT (<see cref="ExitNode.SetupNat"/>: forwarding + MASQUERADE for the overlay space) is installed for the process's
/// lifetime and torn down on dispose. That host plumbing is process-scoped, never gated on approval, and its failure is
/// NON-FATAL: the node stays registered and Up with a recorded, logged reason (egress is broken, the node is not). Launched
/// unconditionally from Program.cs Serve() — there is NO enable/disable path by plan decision (revoking the approval is the
/// runtime control). NEVER fatal: any failure (no /dev/net/tun, refused join, registration timeout) degrades to a logged
/// <c>[server-node]</c> state and coordination keeps running untouched. A refused join or a silent server is no longer
/// terminal either (#433): the join retries on <see cref="MeshNode.ReconnectBackoff"/>'s ladder (1 s doubling to 30 s)
/// until it succeeds or the server stops — between attempts the state reads Disabled with the last failure's reason,
/// and a late success reaches the mesh listener through <see cref="OverlayIpChanged"/>.</summary>
public sealed class EmbeddedServerNode : IAsyncDisposable
{
    /// <summary>Budget for the first registration — same 15 s overlay-IP wait the client engine uses (SessionPump.PumpAsync).</summary>
    private static readonly TimeSpan DefaultRegistrationTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The production tun name pattern — a distinct prefix from the client's "idnet%d" so the server node's
    /// device never collides with an idnet-client on the same host.</summary>
    private const string TunPattern = "idnetE%d";

    /// <summary>How often the overlay-IP watch rechecks — the client engine's discipline (SessionPump.PumpAsync polls every 5 s).</summary>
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

    /// <summary>Completes once startup has settled its FIRST state — Up, or the first join failure (#433): a node
    /// retrying its join no longer holds Program.cs's await hostage. It never faults, so awaiting is always safe;
    /// a node that joins LATE (after a failure settled it Disabled) raises <see cref="OverlayIpChanged"/> instead —
    /// the mesh listener's rebind hook. The FULL startup task — retries included — is <see cref="_startup"/>, which
    /// DisposeAsync awaits.</summary>
    public Task Startup => _startupSettled.Task;

    private readonly TaskCompletionSource _startupSettled = new(TaskCreationOptions.RunContinuationsAsynchronously); // (#433) settles on the FIRST settled state — Up or the first join failure — so Program.cs's await never blocks on a retrying node; a late success follows through OverlayIpChanged

    private readonly Action<LogLevel, string>? _log; // leveled lifecycle lines ([server-node]) — always on in production
    private readonly Action<string>? _nodeDiag;     // MeshNode's own event diag (the caller routes it to the debug level, like every other diag sink)
    private readonly Func<ITun> _createTun;
    private readonly bool _applyHostShape;          // false when the tun factory was overridden (tests): host routing is never touched then
    private readonly Func<string?>? _setupNat;       // exit-role forwarding + MASQUERADE; null = the step does not run (non-Linux, or a tun-override test). Spec #639: it returns the NAMED v6 refusal when the host has no v6 uplink (the v4 NAT still stands) — null when the v6 half installed.
    private readonly Action? _teardownNat;          // best-effort counterpart, run once on dispose when the setup was attempted
    private readonly Func<ExitNatEvidence>? _probeNat; // kernel read-back AFTER the setup (#334); null = no way to verify (non-Linux host)
    private readonly TimeSpan _registrationTimeout;
    private readonly CancellationTokenSource _cts = new();

    private Task? _startup;                         // the FULL startup task (retries included, #433) — assigned by Launch before it returns; DisposeAsync awaits it, Startup reads the earlier-settled _startupSettled instead
    private Task? _watch;                           // the overlay-IP reassignment loop (assigned once the node is up; cancelled via _cts)
    private volatile MeshNode? _node;               // set once constructed, disposed in DisposeAsync (MeshNode does not dispose the tun)
    private CancellationTokenSource? _attemptCts;   // (#433) the in-flight join attempt's linked CTS — cancelled to tear a failed attempt down; disposed by DisposeAsync when the server stops mid-attempt
    private string? _lastFailureReason;             // (#433) the reason NoteJoinFailure last logged — a repeat of the same reason logs Debug, a first or changed reason Warn
    private ITun? _tun;                             // owned from creation on: our device to close alongside the node
    private int _disposed;                          // 0/1 via Interlocked — Serve()'s finally and test teardown can both reach DisposeAsync
    private bool _natAttempted;                     // set before the setup runs (success or throw): only then does dispose drain its chains

    private EmbeddedServerNode(Action<LogLevel, string>? log, Action<string>? nodeDiag, Func<ITun> createTun, bool applyHostShape,
        Func<string?>? setupNat, Action? teardownNat, Func<ExitNatEvidence>? probeNat, TimeSpan registrationTimeout)
    {
        _log = log; _nodeDiag = nodeDiag; _createTun = createTun; _applyHostShape = applyHostShape;
        _setupNat = setupNat; _teardownNat = teardownNat; _probeNat = probeNat;
        _registrationTimeout = registrationTimeout;
    }

    /// <summary>Launches the server's own mesh node and returns immediately (bootstrap + registration run in background):
    /// load-or-create the identity through <see cref="ServerNodeIdentity.TryLoadOrCreate"/>, join our own server over loopback with <see cref="DataTransport.Tcp"/> — through the same
    /// Noise IK control session as every client (its own record + <paramref name="serverPub"/>, plan per-client-keys), then apply
    /// host shape and the exit NAT once the overlay IP is up. Never throws: expected failures land as Disabled + a
    /// logged reason. A refused join or a silent server is not terminal (#433): the join retries on
    /// <see cref="MeshNode.ReconnectBackoff"/>'s ladder until it succeeds or the server stops; <see cref="Startup"/>
    /// settles on the FIRST settled state and a late success raises <see cref="OverlayIpChanged"/>.</summary>
    /// <param name="serverPub">The server's static public key (server-key.json): the handshake key the node dials, exactly like a
    /// client config's <c>serverPubHex</c>.</param>
    /// <param name="log">Leveled lifecycle lines ([server-node]) — always on in production: up/IP reassigned/NAT on Info,
    /// degradations Warn, a failed NAT setup Error. The identity bootstrap's diag lines ride it at <see cref="LogLevel.Debug"/>.</param>
    /// <param name="nodeDiag">MeshNode's own event diag — the caller routes it to the debug level, like every other diag sink.</param>
    /// <param name="tunFactoryOverride">Test seam: supplies the tun instead of <c>LinuxTun("idnetE%d")</c> AND skips host
    /// shape + NAT entirely, so CI never touches host routing or iptables. Production passes null.</param>
    /// <param name="natSetupOverride">Test seam: replaces <c>ExitNode.SetupNat()</c> (record instead of spawning iptables).
    /// Effective value: the override when given; otherwise the production setup on Linux with the host shape applied;
    /// otherwise null — the step does not run.</param>
    /// <param name="natTeardownOverride">Test seam: replaces <c>ExitNode.TeardownNat()</c>, same effective-value rule as
    /// <paramref name="natSetupOverride"/>. Run once on dispose, best-effort, and only when the setup was attempted.</param>
    /// <param name="natProbeOverride">Test seam: replaces the kernel read-back that decides the recorded exit-NAT outcome
    /// (<c>ip_forward</c> + the <c>IDNET</c>/<c>IDFWD</c> chains). Effective value: the override when given; otherwise the
    /// production probe on Linux; otherwise null — no evidence is read and the setup's own no-throw result stands (the
    /// non-Linux host has no NAT step at all).</param>
    /// <param name="registrationTimeout">Test seam: shrinks the 15 s overlay-IP budget so refused/timeout cases settle
    /// fast; null = the engine's budget.</param>
    public static EmbeddedServerNode Launch(ClientStore clients, string dataDir, byte[] serverPub, int serverTcpPort, int serverUdpPort,
        Action<LogLevel, string>? log = null, Action<string>? nodeDiag = null,
        Func<ITun>? tunFactoryOverride = null, Func<string?>? natSetupOverride = null, Action? natTeardownOverride = null,
        Func<ExitNatEvidence>? natProbeOverride = null, TimeSpan? registrationTimeout = null)
    {
        var applyHostShape = tunFactoryOverride is null; // the tun override is also the "no host state" switch (tests): no net config, no NAT
        var hostNat = applyHostShape && OperatingSystem.IsLinux(); // production is Linux-only; elsewhere the node is a plain member
        var setupNat = natSetupOverride ?? (hostNat ? () => ExitNode.SetupNat() : null); // spec #639: the production setup returns the named v6 refusal when the host has no v6 uplink
        var teardownNat = natTeardownOverride ?? (hostNat ? () => ExitNode.TeardownNat() : null);
        var probeNat = natProbeOverride ?? (hostNat ? ProbeExitNat : null);
        if (setupNat is null && applyHostShape)
        {
            log?.Invoke(LogLevel.Warn, "[server-node] nat off: exit-role NAT needs a Linux host — running as a plain mesh member");
        }

        var runner = new EmbeddedServerNode(log, nodeDiag, tunFactoryOverride ?? DefaultTun, applyHostShape, setupNat, teardownNat, probeNat,
            registrationTimeout ?? DefaultRegistrationTimeout);
        runner._startup = Task.Run(() => runner.RunAsync(clients, dataDir, serverPub, serverTcpPort, serverUdpPort)); // RunAsync catches everything — no unobserved fault path
        return runner;
    }

    private static ITun DefaultTun() => new LinuxTun(TunPattern); // throws TunException without /dev/net/tun or CAP_NET_ADMIN → the disabled path below (AC: graceful degradation)

    /// <summary>Where <see cref="ProbeExitNat"/> reads the kernel's forwarding switch.</summary>
    private const string IpForwardPath = "/proc/sys/net/ipv4/ip_forward";

    /// <summary>The shared bounded runner for the read-back (#245 house rule): the two chain dumps answer in
    /// milliseconds; the bound is for a wedged xtables-lock holder.</summary>
    private static readonly ProcessRunner NatProbeRunner = new();

    private static readonly TimeSpan NatProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The production read-back (#334 F1): <c>ip_forward</c> straight from procfs and the two chain dumps through
    /// the bounded <see cref="ProcessRunner"/> (the same spawn seam every host command uses), parsed by the pure
    /// <see cref="LinuxProbe.AssessExitNat"/> the client doctor already relies on. Read-only; never throws.</summary>
    private static ExitNatEvidence ProbeExitNat()
    {
        string? forward = null;
        try { forward = File.ReadAllText(IpForwardPath); } catch { forward = null; } // unreadable = unknown, Assess phrases it
        var (natOut, natReason) = TryProbe("iptables", $"-t nat -S {LinuxProbe.ExitNatChain}");
        var (fwdOut, fwdReason) = TryProbe("iptables", $"-S {LinuxProbe.ExitFwdChain}");
        var (forwardOn, natPresent, fwdPresent, detail) = LinuxProbe.AssessExitNat(forward, natOut, natReason, fwdOut, fwdReason);
        return new ExitNatEvidence(forwardOn, natPresent, fwdPresent, detail);
    }

    /// <summary>Read-only probe capture keeping the failure side too: (stdout, null) on success, (null, reason) otherwise —
    /// a nonzero exit quotes the command and its stderr, a timeout the runner's own message.</summary>
    private static (string? Out, string? Reason) TryProbe(string fileName, string arguments)
    {
        try
        {
            var result = NatProbeRunner.Run(fileName, ProcessRunner.SplitArguments(arguments), NatProbeTimeout);
            return result.ExitCode == 0
                ? (result.StandardOutput, null)
                : (null, $"`{fileName} {arguments}` exited {result.ExitCode}: {result.StandardError.Trim()}");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>The whole startup sequence — identity, tun, the join (retried on <see cref="MeshNode.ReconnectBackoff"/>'s
    /// ladder until it succeeds or the server stops, #433), host shape, exit NAT, then the overlay-IP watch. Any failure
    /// before "up" ends in <see cref="Disable"/>, except the NAT setup whose failure is only recorded (the node stays Up)
    /// and a failed join attempt between retries, which lands as <see cref="NoteJoinFailure"/> (Disabled + the reason
    /// while the next attempt waits); this method never propagates anything to <see cref="_startup"/>.</summary>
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

            // (#433) The join retries on the client supervisor's own ladder (MeshNode.ReconnectBackoff: 1 s doubling to
            // 30 s) until it succeeds or the server stops: a refused join (admission budget spent, device revoked…) or a
            // silent server no longer strands the node Disabled forever. Every attempt is a fresh MeshNode on the SAME
            // tun (the failed one is disposed before the next dials); between attempts the state reads Disabled with the
            // LAST failure's reason and Startup has already settled — a late success reaches the mesh listener through
            // OverlayIpChanged below. Terminal failures (no identity, no tun, a cancelled stop) never reach this loop.
            MeshNode? node = null;
            IPAddress? ip = null;
            var attempt = 0;
            while (true)
            {
                attempt++;
                var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token); // the attempt's own cancellation — cancelled to tear a failed attempt down without touching the node's shutdown token
                _attemptCts = attemptCts;
                node = new MeshNode(KeyPair.FromPrivate(Convert.FromHexString(identity.NodeKeyHex)), serverPub, tun, new MeshNode.Options(
                    ServerControlTcp: new IPEndPoint(IPAddress.Loopback, tcpPort), // our own CoordinationServer over loopback — the same sealed IK control session as every client (there is no plain control mode)
                    ServerUdp: new IPEndPoint(IPAddress.Loopback, udpPort),        // unused while the tcp data-link holds; WhoAmI probing stays silent on this transport (MeshNode.WhoAmILoopAsync skips it under Tcp)
                    Transport: DataTransport.Tcp,                                  // frames ride the data-link to our own server, which relays them like every other member's (the data plane is relay-only) — no UDP presence on loopback
                    AdvertiseGateway: true,                                        // the built-in exit: the claim is ALWAYS advertised; the effective role is claim && approval (#213) — inactive until the operator approves the `server` record
                    FullTunnel: false,                                             // never a default route from here: this node forwards members' packets, it never routes the host's own traffic through the tunnel
                    NetworkId: NetworkInfo.DefaultNetworkId, Name: identity.Name, Diag: _nodeDiag));
                _node = node;

                // The SessionPump.PumpAsync pattern: surface the REAL registration fault instead of letting it masquerade as an overlay-IP timeout. OverlayIp is set by ApplyRegistration during StartAsync.
                var startTask = node.StartAsync(attemptCts.Token);
                var ipWait = NetConfig.WaitForOverlayIpAsync(() => node.OverlayIp, _registrationTimeout); // the same "registered" signal clients poll for
                if (await Task.WhenAny(startTask, ipWait).ConfigureAwait(false) == startTask && startTask.IsFaulted)
                {
                    var reason = FailureReason(startTask); // null when the fault was our own cancellation — a graceful stop, not an error
                    if (reason is not null)
                    {
                        if (!await FailAttemptAsync(node, attemptCts, startTask, reason, attempt).ConfigureAwait(false))
                        {
                            return; // stopped mid-backoff: the graceful stop owns the state from here
                        }

                        continue; // next rung of the ladder
                    }
                    // reason null: the fault was our own cancellation — fall through to the stopped-before-registration check below (terminal)
                }

                ip = _cts.IsCancellationRequested ? null : await ipWait.ConfigureAwait(false); // registered (ip set), budget expired (null), or stopped before that
                if (ip is null)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        Disable("stopped before registration completed"); // terminal: DisposeAsync cancelled us — the ladder stops with the process
                        return;
                    }

                    // The budget expired without an overlay IP (#433): our own server refused the join or did not answer —
                    // the same retryable shape as a faulted StartAsync, so it climbs the ladder instead of settling Disabled.
                    if (!await FailAttemptAsync(node, attemptCts, startTask, $"no overlay IP within {(int)_registrationTimeout.TotalSeconds} s — our own server refused the join or did not answer on loopback", attempt).ConfigureAwait(false))
                    {
                        return; // stopped mid-backoff
                    }

                    continue;
                }

                // Registered. StartAsync may still be running (the data-link comes up after registration and its
                // supervisor retries on its own schedule) — observe its eventual completion so a cancellation fault at
                // teardown never lands unobserved.
                _ = ObserveAsync(startTask);
                break;
            }

            if (node is null || ip is null)
            {
                return; // unreachable today — the loop breaks only with a registered node + IP; keeps the up sequence's null analysis honest
            }

            // Host shape: address + aggregate overlay-subnet route ONLY (ServerNodeIface.Configure → NetConfig.ConfigureInterface):
            // no default route, no DNS. Skipped entirely when the tun factory was overridden so tests never touch host routing;
            // production is Linux-only anyway. Spec #639: the /128 overlay IPv6 + the network's /48 route ride the same
            // shape — the node's directory entry carries the v6 half, so its TUN must hold it too.
            if (_applyHostShape && OperatingSystem.IsLinux())
            {
                ServerNodeIface.Configure(tun.Name, ip, node.OverlaySubnet, node.OverlayIpv6, node.OverlaySubnetIpv6);
            }

            // Exit NAT: forwarding + MASQUERADE for the overlay space, the node's built-in-exit half. Process-scoped and never
            // gated on #213 approval (approval gates discovery/routing, not host plumbing). The setup itself never reports a
            // host failure (each sysctl/iptables spawn is best-effort on the shared runner), so the outcome is the KERNEL's
            // read-back — forwarding on AND both chains present. NON-FATAL either way: a broken setup is recorded and logged at
            // Error, and the node still registers and turns Up — egress is broken, the node is not.
            if (_setupNat is { } setupNat)
            {
                _natAttempted = true; // dispose drains the chains from here on — a setup that throws may have installed some
                try
                {
                    var v6Refusal = setupNat(); // spec #639: the NAMED v6 refusal when the host has no v6 uplink — the v4 NAT below still stands, so it rides a Warn, not the outcome
                    var evidence = _probeNat?.Invoke(); // null only when there is no way to verify (non-Linux host — no setup either)
                    if (evidence is { Ok: false } failed)
                    {
                        State.SetExitNat(false, failed.Detail);
                        _log?.Invoke(LogLevel.Error, $"[server-node] nat off: {failed.Detail} — egress is broken, the node stays up");
                    }
                    else
                    {
                        State.SetExitNat(true, null);
                        _log?.Invoke(LogLevel.Info, $"[server-node] nat on: forwarding + MASQUERADE for {ExitNode.OverlaySpace} enabled");
                    }

                    if (v6Refusal is not null)
                    {
                        _log?.Invoke(LogLevel.Warn, $"[server-node] {v6Refusal}");
                    }
                }
                catch (Exception ex)
                {
                    var reason = ex.Message.Length > 0 ? ex.Message : ex.GetType().Name;
                    State.SetExitNat(false, reason);
                    _log?.Invoke(LogLevel.Error, $"[server-node] nat off: {reason} — egress is broken, the node stays up");
                }
            }

            // Client Engine's IP-reassignment discipline: a server restart resets its IP allocator, so a later registration
            // may hand out a NEW overlay IP. The watch below re-applies the host shape and raises OverlayIpChanged so the
            // web mesh listener follows the reassignment —
            // it lives for the node's lifetime on its own task (Startup settles first, dispose cancels the watch via _cts).
            State.SetUp(ip); // the status surface (step 2.3) reads this
            _log?.Invoke(LogLevel.Info, $"[server-node] server node up at {ip}");
            _watch = Task.Run(() => WatchIpAsync(node, tun, ip), _cts.Token);

            // (#433) A LATE success: Startup already settled Disabled on the first join failure, so Program.cs's await
            // returned without binding — raise the mesh listener's rebind hook with the address the node now holds. On a
            // first-attempt success Startup has NOT settled yet (this method is still running), so the event stays silent
            // and Program.cs binds from the settled Up state exactly as before.
            if (_startupSettled.Task.IsCompleted)
            {
                RaiseOverlayIpChanged(ip);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // graceful stop mid-bootstrap (DisposeAsync cancelled us) — leave the state as-is; DisposeAsync is on it
        }
        catch (Exception ex) // ANY failure — no tun, refused join, corrupt key, store trouble: a logged disabled state, never fatal to the coordination process (AC)
        {
            Disable(ex.Message.Length > 0 ? ex.Message : ex.GetType().Name);
        }
        finally
        {
            _startupSettled.TrySetResult(); // the first settled state is final for Startup (#433): Up here, or whatever Disable/NoteJoinFailure already landed — idempotent either way
        }
    }

    /// <summary>The SessionPump.PumpAsync watch loop: every <see cref="IpPollInterval"/> recheck the assigned IP; on a
    /// reassignment re-apply the host shape and raise <see cref="OverlayIpChanged"/> (the web mesh
    /// listener's hook). Exits when cancelled. Never sets Disabled: a live
    /// session with a moved IP is a reconfiguration, not a loss of service.</summary>
    private async Task WatchIpAsync(MeshNode node, ITun tun, IPAddress configuredIp)
    {
        var configured = configuredIp; // the discipline's baseline (Engine's s.ConfiguredIp): refreshed after every successful apply, so a settled address stops re-firing the branch
        var configured6 = node.OverlayIpv6; // spec #639: the /128 overlay IPv6 baseline — watched beside the v4 one
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                try { await Task.Delay(IpPollInterval, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                var cur = node.OverlayIp;
                var cur6 = node.OverlayIpv6; // spec #639: the /128 overlay IPv6 is watched beside it — a restart re-sequences both
                if (cur is null || (cur.Equals(configured) && Equals(cur6, configured6)))
                {
                    continue;
                }

                try
                {
                    if (_applyHostShape && OperatingSystem.IsLinux())
                    {
                        ServerNodeIface.Configure(tun.Name, cur, node.OverlaySubnet, cur6, node.OverlaySubnetIpv6);
                    }

                    State.SetUp(cur);
                    _log?.Invoke(LogLevel.Info, $"[server-node] overlay IP reassigned: {tun.Name} = {cur}/{NetConfig.Prefix(node.OverlaySubnet)}");

                    RaiseOverlayIpChanged(cur); // the web mesh listener follows the reassignment (best-effort — see the event)
                    configured = cur; // baseline refresh, Engine.ConfiguredIp discipline — the next poll compares against the APPLIED address (a failed apply above skips this, so it retries)
                    configured6 = cur6; // spec #639: the v6 baseline refreshes with it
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
        _startupSettled.TrySetResult(); // Startup settles on the FIRST settled state (#433) — idempotent when NoteJoinFailure already settled it
        _log?.Invoke(LogLevel.Warn, $"[server-node] embedded server node unavailable — {reason}");
    }

    /// <summary>Records a failed join attempt WITHOUT ending the node (#433): Disabled with the reason while the next
    /// attempt waits on its <see cref="MeshNode.ReconnectBackoff"/> rung, Startup settles on this first state, and the
    /// log line warns on the first failure or a changed reason — repeats of the same reason log at Debug so a long
    /// outage does not spam Warn.</summary>
    private void NoteJoinFailure(string reason)
    {
        State.SetDisabled(reason);
        _startupSettled.TrySetResult();
        if (string.Equals(reason, _lastFailureReason, StringComparison.Ordinal))
        {
            _log?.Invoke(LogLevel.Debug, $"[server-node] embedded server node unavailable — {reason}");
        }
        else
        {
            _lastFailureReason = reason;
            _log?.Invoke(LogLevel.Warn, $"[server-node] embedded server node unavailable — {reason}");
        }
    }

    /// <summary>Tears a failed join attempt down (#433) and records it: cancel the attempt's linked CTS (its StartAsync
    /// and data-link supervisor unwind), drain the task, dispose the attempt's MeshNode — sockets only; the tun is shared
    /// across attempts and stays ours — then note the failure so the status surface reads Disabled with the reason while
    /// the next attempt waits out its rung. Returns false when the stop landed mid-backoff (the graceful path owns the
    /// state from there); true when the ladder may climb.</summary>
    private async Task<bool> FailAttemptAsync(MeshNode node, CancellationTokenSource attemptCts, Task startTask, string reason, int attempt)
    {
        attemptCts.Cancel();
        try { await startTask.ConfigureAwait(false); } catch { /* the faulted task IS the reason we are retrying */ }
        try { await node.DisposeAsync().ConfigureAwait(false); } catch { /* closing a dead attempt's sockets — nothing left to do about it */ }
        _node = null;
        _attemptCts?.Dispose();
        _attemptCts = null;
        NoteJoinFailure(reason);
        try
        {
            await Task.Delay(MeshNode.ReconnectBackoff(attempt), _cts.Token).ConfigureAwait(false);
            return true; // the rung elapsed — dial again
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return false; // stopped mid-backoff — DisposeAsync is on it
        }
    }

    /// <summary>Swallows a task's eventual completion or fault (#433): the registered attempt's StartAsync can still be
    /// running when the up sequence proceeds (the data-link supervisor retries on its own schedule), and its cancellation
    /// fault at teardown must never land unobserved.</summary>
    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { /* teardown cancellation — the node is going down anyway */ }
    }

    /// <summary>The real registration fault from a faulted StartAsync task — its root exception's message, so the disabled
    /// reason says WHY (rejection reason, server silence, socket error) instead of a generic timeout. Null when every
    /// inner exception was our own cancellation (Engine.FailureReason idiom).</summary>
    private static string? FailureReason(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException)?.Message;

    /// <summary>Stops the server node with the process (Program.cs Serve()'s shutdown path, alongside web/server):
    /// cancel the watch + registration loops, wait for the FULL startup task (retries included, #433 — a node mid-ladder
    /// unwinds on the cancel), close control + data-link sockets and close
    /// our tun device, then drain the exit-NAT rules it installed (one best-effort teardown, only when the setup was
    /// actually attempted — a node that failed before that step, or a non-Linux host, never touches iptables; the setup
    /// is idempotent, so a crash that leaves chains re-converges on the next start). Idempotent; best-effort all the way
    /// down, never throws.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return; // idempotent — Serve()'s finally plus test teardown can both land here
        }

        _cts.Cancel();
        var run = _startup;   // the FULL startup task (retries included) — Startup settles earlier, on the first state (#433)
        if (run is not null)
        {
            try { await run.ConfigureAwait(false); } catch { /* startup failures already landed as a disabled state */ }
        }
        try { if (_watch is { } w) { await w.ConfigureAwait(false); } } catch { /* the watch never faults out of itself */ }
        var node = _node;   // visible after the awaits: written by RunAsync, which has settled — happens-before via the tasks
        if (node is not null)
        {
            try { await node.DisposeAsync().ConfigureAwait(false); } catch { /* closing on the way down — nothing left to do about it */ } // closes control socket → server sees us leave cleanly
        }

        var attemptCts = _attemptCts; // (#433) an attempt still in flight when the server stopped: its linked CTS is ours to close (RunAsync has settled — nothing writes it now)
        if (attemptCts is not null)
        {
            _attemptCts = null;
            try { attemptCts.Dispose(); } catch { /* best effort */ }
        }

        var tun = _tun;     // ours, never MeshNode's: close it here or the kernel device leaks until process exit
        try { tun?.Dispose(); } catch { /* best effort */ }

        var teardownNat = _teardownNat; // after the node/tun are closed: undo forwarding + MASQUERADE once, best-effort (never a throw on shutdown)
        if (_natAttempted)             // …and only when the setup actually ran: a node that failed earlier (or a non-Linux host) installed nothing
        {
            try { teardownNat?.Invoke(); } catch { /* the setup is idempotent — the next start re-converges */ }
        }

        _cts.Dispose();
    }
}
