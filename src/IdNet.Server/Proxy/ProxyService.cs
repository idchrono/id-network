using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using IdNet.Server.Net;

namespace IdNet.Server.Proxy;

/// <summary>The slice of <see cref="EmbeddedExitNode"/> the proxy depends on — its startup barrier, state, node id and
/// overlay-IP reassignment event. A seam so tests drive the lifecycle without a TUN.</summary>
public sealed record ProxyExitSource(Task Startup, Func<ExitNodeState.View> State, Func<string?> NodeIdHex, Action<Action<IPAddress>> SubscribeOverlayIpChanged)
{
    public static ProxyExitSource From(EmbeddedExitNode exit) =>
        new(exit.Startup, () => exit.State.Current, () => exit.NodeIdHex, h => exit.OverlayIpChanged += h);
}

/// <summary>The server's SOCKS5 proxy on its mesh IP (plan server-socks5-proxy): owns proxy.json (persisted like
/// <see cref="Backup.BackupService"/> — atomic tmp+move, 0600), the PBKDF2 password and its verified-credential cache,
/// the device gate (source overlay IP → registry device, evaluated per connection) and the live
/// <see cref="Socks5Server"/>. The listener binds ONLY <c>&lt;exit-node overlay ip&gt;:&lt;port&gt;</c>: it starts once the
/// embedded exit node is Up and the config is enabled, follows <c>OverlayIpChanged</c>, and every config change is
/// applied live (start / stop / rebind; a password or allow-list change only affects new connections). Never fatal —
/// a failed bind lands in <see cref="Status"/> and the log.</summary>
public sealed class ProxyService : IAsyncDisposable
{
    public const int DefaultIterations = 210_000;
    public const int MinPasswordLength = 12;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;
    private const int MaxCredentialBytes = 255; // RFC 1929: one length byte each for username and password
    private const string FileName = "proxy.json";
    private const string TmpSuffix = ".tmp";
    private const string ExitNodeName = "exit-node"; // EmbeddedExitNode's device name (suffixed "exit-node-xxxx" on a collision)
    private static readonly TimeSpan OwnAddressTtl = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // Mutable stored row: the JSON (de)serializer needs plain setters.
    private sealed class StoredFile
    {
        public bool Enabled { get; set; }
        public int Port { get; set; } = ProxyConfig.DefaultPort;
        public string? Username { get; set; }
        public ProxyPasswordHash? Password { get; set; }
        public ProxyAllowMode AllowMode { get; set; } = ProxyAllowMode.All;
        public List<string> AllowedDevices { get; set; } = [];
    }

    private readonly object _gate = new();      // config, credential cache, status fields — short critical sections only
    private readonly object _applyGate = new(); // serializes listener transitions (a stop waits for relays to close)
    private readonly object _ownGate = new();
    private readonly string _path;
    private readonly Func<IReadOnlyList<MemberSnapshot>> _members;
    private readonly ClientStore _clients;
    private readonly IServerAddress? _publicAddress;
    private readonly HashSet<int> _reservedPorts;
    private readonly Action<LogLevel, string>? _log;
    private readonly int _iterations;
    private readonly Socks5Options _socksOptions;
    private readonly bool _allowLoopbackTests;
    private readonly Socks5DestinationFilter _filter;

    private StoredFile _file;
    private byte[]? _cachedDigest;   // SHA-256 of the last accepted password; cleared on a password change
    private int _credentialGeneration;
    private int _pbkdf2Derivations;
    private ProxyExitSource? _exit;
    private Socks5Server? _server;
    private string? _unavailableReason;
    private IReadOnlyCollection<IPAddress>? _own;
    private DateTime _ownAtUtc;
    private int _disposed;

    /// <param name="dataDir">The server's data dir — proxy.json lives in it.</param>
    /// <param name="members">Live registry members (<see cref="CoordinationServer.SnapshotMembers"/>).</param>
    /// <param name="clients">The device records — revocation and the persisted-IP fallback of the device gate.</param>
    /// <param name="publicAddress">The server's WAN address — denied as a proxy destination, refreshed on change.</param>
    /// <param name="reservedPorts">The server's own ports (coordination, web, download) — refused as the proxy port.</param>
    /// <param name="log">Leveled sink ([proxy] lines + the SOCKS server's own); null = silent.</param>
    /// <param name="pbkdf2Iterations">Test seam: PBKDF2 cost for NEW hashes (stored hashes keep their own count).</param>
    /// <param name="socksOptions">Test seam: SOCKS limits/timeouts; null = production defaults.</param>
    /// <param name="allowLoopbackTests">Test seam: lets the SOCKS server accept non-overlay sources (127.0.0.1).</param>
    /// <param name="filterOverride">Test seam: replaces the public-internet-only destination filter.</param>
    public ProxyService(
        string dataDir,
        Func<IReadOnlyList<MemberSnapshot>> members,
        ClientStore clients,
        IServerAddress? publicAddress = null,
        IEnumerable<int>? reservedPorts = null,
        Action<LogLevel, string>? log = null,
        int pbkdf2Iterations = DefaultIterations,
        Socks5Options? socksOptions = null,
        bool allowLoopbackTests = false,
        Socks5DestinationFilter? filterOverride = null)
    {
        var dir = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, FileName);
        _members = members;
        _clients = clients;
        _publicAddress = publicAddress;
        _reservedPorts = [.. reservedPorts ?? []];
        _log = log;
        _iterations = pbkdf2Iterations;
        _socksOptions = socksOptions ?? new Socks5Options();
        _allowLoopbackTests = allowLoopbackTests;
        _filter = filterOverride ?? new Socks5DestinationFilter(OwnAddresses);
        _file = Load();
        if (_publicAddress is not null)
        {
            _publicAddress.Changed += InvalidateOwnAddresses;
        }
    }

    /// <summary>The current settings (the password only as its hash).</summary>
    public ProxyConfig Config
    {
        get
        {
            lock (_gate)
            {
                return Snapshot(_file);
            }
        }
    }

    /// <summary>listening (endpoint + active connections) | stopped (disabled) | unavailable (enabled, not bound — why).</summary>
    public ProxyStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (_server is { } s)
                {
                    return new(ProxyStatus.Listening, s.LocalEndPoint.ToString(), null, s.ActiveConnections);
                }

                return _file.Enabled
                    ? new(ProxyStatus.Unavailable, null, _unavailableReason ?? "waiting for the embedded exit node", 0)
                    : new(ProxyStatus.Stopped, null, null, 0);
            }
        }
    }

    /// <summary>PBKDF2 derivations performed by the verifier so far — tests observe the verified-credential cache.</summary>
    internal int Pbkdf2Derivations => Volatile.Read(ref _pbkdf2Derivations);

    // ---- config ----------------------------------------------------------------------------

    /// <summary>Partial update: nulls keep the current values; a non-null <paramref name="password"/> sets a new one
    /// (and clears the credential cache); an empty <paramref name="username"/> clears it. Throws ArgumentException
    /// (the API maps it to 400): port outside 1024..65535 or one of the server's own ports, a password shorter than
    /// 12 characters, a credential longer than 255 bytes, or enabled without a username + password. Persists, then
    /// applies live.</summary>
    public ProxyConfig UpdateConfig(bool? enabled = null, int? port = null, string? username = null, string? password = null,
        ProxyAllowMode? allowMode = null, IReadOnlyList<string>? allowedDevices = null)
    {
        if (port is int p)
        {
            ValidatePort(p);
        }

        if (username is not null && Encoding.UTF8.GetByteCount(username.Trim()) > MaxCredentialBytes)
        {
            throw new ArgumentException($"username must be at most {MaxCredentialBytes} bytes");
        }

        ProxyPasswordHash? newHash = null;
        if (password is not null)
        {
            if (password.Length < MinPasswordLength)
            {
                throw new ArgumentException($"password must be at least {MinPasswordLength} characters");
            }

            if (Encoding.UTF8.GetByteCount(password) > MaxCredentialBytes)
            {
                throw new ArgumentException($"password must be at most {MaxCredentialBytes} bytes");
            }

            newHash = HashPassword(password, _iterations); // the slow part — outside the lock
        }

        bool wasEnabled, isEnabled;
        lock (_gate)
        {
            var next = new StoredFile
            {
                Enabled = enabled ?? _file.Enabled,
                Port = port ?? _file.Port,
                Username = username is null ? _file.Username : (username.Trim() is { Length: > 0 } u ? u : null),
                Password = newHash ?? _file.Password,
                AllowMode = allowMode ?? _file.AllowMode,
                AllowedDevices = allowedDevices is null ? _file.AllowedDevices : NormalizeDevices(allowedDevices),
            };
            if (next.Enabled && (next.Username is null || next.Password is null))
            {
                throw new ArgumentException("enabling the proxy requires a username and a password");
            }

            wasEnabled = _file.Enabled;
            isEnabled = next.Enabled;
            Persist(next);
            _file = next;
            if (newHash is not null || username is not null)
            {
                _cachedDigest = null;
                _credentialGeneration++;
            }
        }

        if (wasEnabled != isEnabled)
        {
            Log(LogLevel.Info, $"[proxy] {(isEnabled ? "enabled" : "disabled")} from the web ui");
        }

        Apply();
        return Config;
    }

    private void ValidatePort(int port)
    {
        if (port is < MinPort or > MaxPort)
        {
            throw new ArgumentException($"port must be {MinPort}..{MaxPort}, got {port}");
        }

        if (_reservedPorts.Contains(port))
        {
            throw new ArgumentException($"port {port} is already used by the server itself");
        }
    }

    // ---- lifecycle -------------------------------------------------------------------------

    /// <summary>Production wiring: follow the embedded exit node (see the seam overload).</summary>
    public Task AttachExitNode(EmbeddedExitNode exit, CancellationToken ct = default) => AttachExitNode(ProxyExitSource.From(exit), ct);

    /// <summary>Waits (in background) for the exit node's startup to settle, then applies the config — binding when the
    /// node is Up and the proxy enabled — and rebinds on every overlay-IP reassignment. The returned task completes after
    /// that first apply (tests await it; Program fire-and-forgets it). Cancelled ⇒ nothing is bound.</summary>
    public Task AttachExitNode(ProxyExitSource exit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _exit = exit;
        }

        exit.SubscribeOverlayIpChanged(_ =>
        {
            if (!ct.IsCancellationRequested)
            {
                Apply();
            }
        });
        return Task.Run(async () =>
        {
            try { await exit.Startup.ConfigureAwait(false); } catch { /* EmbeddedExitNode never faults — belt against future changes */ }

            if (ct.IsCancellationRequested)
            {
                return; // shutting down: don't bind a listener nobody will close cleanly
            }

            Apply();
        }, ct);
    }

    /// <summary>Brings the listener in line with the config and the exit node: start, stop, rebind (ip or port moved)
    /// or keep (same endpoint — live relays survive credential and allow-list edits). Serialized; never throws.</summary>
    public void Apply()
    {
        lock (_applyGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            ProxyExitSource? exit;
            bool enabled;
            int port;
            Socks5Server? current;
            lock (_gate)
            {
                exit = _exit;
                enabled = _file.Enabled;
                port = _file.Port;
                current = _server;
            }

            IPEndPoint? desired = null;
            string? reason = null;
            if (enabled)
            {
                if (exit is null)
                {
                    reason = "waiting for the embedded exit node";
                }
                else
                {
                    var view = exit.State();
                    if (view.Status == ExitNodeStatus.Up && view.OverlayIp is { } ip)
                    {
                        desired = new IPEndPoint(ip, port);
                    }
                    else
                    {
                        reason = view.Status == ExitNodeStatus.Starting
                            ? "the embedded exit node is starting"
                            : $"the embedded exit node is unavailable{(view.Reason is { } r ? $": {r}" : "")}";
                    }
                }
            }

            if (current is not null && desired is not null && current.LocalEndPoint.Equals(desired))
            {
                return; // already listening there
            }

            if (current is not null)
            {
                lock (_gate)
                {
                    _server = null;
                }

                current.DisposeAsync().AsTask().GetAwaiter().GetResult(); // logs "stopped listening"
            }

            if (desired is null)
            {
                lock (_gate)
                {
                    _unavailableReason = reason;
                }

                return;
            }

            try
            {
                var server = new Socks5Server(desired, _socksOptions, AuthorizeSource,
                    (u, pw) => ValueTask.FromResult(VerifyCredentials(u, pw)), _filter, _log, _allowLoopbackTests); // logs "listening on"
                lock (_gate)
                {
                    _server = server;
                    _unavailableReason = null;
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _unavailableReason = $"cannot bind {desired}: {ex.Message}";
                }

                Log(LogLevel.Error, $"[proxy] cannot bind {desired}: {ex.Message}");
            }
        }
    }

    /// <summary>Stops the listener (closing every relay) and detaches from the address feed.</summary>
    public async ValueTask DisposeAsync()
    {
        Socks5Server? server;
        lock (_applyGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                server = _server;
                _server = null;
            }
        }

        if (_publicAddress is not null)
        {
            _publicAddress.Changed -= InvalidateOwnAddresses;
        }

        if (server is not null)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ---- gates -----------------------------------------------------------------------------

    /// <summary>The device gate (per connection, before any auth): the source overlay IP must belong to a live
    /// member (or a persisted assignment), whose record exists and is not revoked, that is not the embedded exit
    /// node itself, and — in Selected mode — that is on the allow-list. null = reject.</summary>
    internal Socks5Peer? AuthorizeSource(IPAddress source)
    {
        var ip = source.ToString();
        var nodeId = _members().FirstOrDefault(m => m.OverlayIp == ip)?.NodeIdHex
            ?? _clients.GetAssignedIps().FirstOrDefault(a => a.Ip == ip).NodeIdHex;
        if (nodeId is null || _clients.FindByNodeId(nodeId) is not { Revoked: false } record)
        {
            return null; // unknown or revoked
        }

        ProxyExitSource? exit;
        ProxyAllowMode mode;
        List<string> allowed;
        lock (_gate)
        {
            exit = _exit;
            mode = _file.AllowMode;
            allowed = _file.AllowedDevices;
        }

        if (IsExitNode(record, exit))
        {
            return null;
        }

        if (mode == ProxyAllowMode.Selected && !allowed.Contains(nodeId, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        return new Socks5Peer(nodeId, record.Name);
    }

    private static bool IsExitNode(ClientEntry record, ProxyExitSource? exit) =>
        string.Equals(record.NodeIdHex, exit?.NodeIdHex(), StringComparison.OrdinalIgnoreCase)
        || string.Equals(record.Name, ExitNodeName, StringComparison.OrdinalIgnoreCase)
        || record.Name.StartsWith(ExitNodeName + "-", StringComparison.OrdinalIgnoreCase);

    /// <summary>RFC 1929 credential check. The username is compared in constant time (over SHA-256 digests, so the
    /// length does not leak either); the password first against the cached SHA-256 of the last accepted one
    /// (<see cref="CryptographicOperations.FixedTimeEquals"/>), falling back to PBKDF2 + a constant-time compare, which
    /// refills the cache on success. A credential change between the check and the refill leaves the cache empty.</summary>
    internal bool VerifyCredentials(string username, string password)
    {
        string? expectedUser;
        ProxyPasswordHash? stored;
        byte[]? cached;
        int generation;
        lock (_gate)
        {
            expectedUser = _file.Username;
            stored = _file.Password;
            cached = _cachedDigest;
            generation = _credentialGeneration;
        }

        if (expectedUser is null || stored is null)
        {
            return false;
        }

        var userOk = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(username)), SHA256.HashData(Encoding.UTF8.GetBytes(expectedUser)));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        if (cached is not null && CryptographicOperations.FixedTimeEquals(digest, cached))
        {
            return userOk;
        }

        Interlocked.Increment(ref _pbkdf2Derivations);
        bool passOk;
        try
        {
            var salt = Convert.FromBase64String(stored.SaltB64);
            var expected = Convert.FromBase64String(stored.HashB64);
            var derived = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, stored.Iterations, HashAlgorithmName.SHA256, expected.Length);
            passOk = CryptographicOperations.FixedTimeEquals(derived, expected);
        }
        catch (FormatException)
        {
            return false; // a hand-edited, corrupt hash never verifies
        }

        if (passOk && userOk)
        {
            lock (_gate)
            {
                if (generation == _credentialGeneration)
                {
                    _cachedDigest = digest;
                }
            }
        }

        return passOk && userOk;
    }

    private static ProxyPasswordHash HashPassword(string password, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        return new ProxyPasswordHash(Convert.ToBase64String(salt), Convert.ToBase64String(hash), iterations);
    }

    /// <summary>The server's own addresses for the destination filter: the public address plus every local interface
    /// address, cached briefly and dropped on a public-address change.</summary>
    private IReadOnlyCollection<IPAddress> OwnAddresses()
    {
        lock (_ownGate)
        {
            if (_own is { } cached && DateTime.UtcNow - _ownAtUtc < OwnAddressTtl)
            {
                return cached;
            }
        }

        var list = new List<IPAddress>();
        if (_publicAddress?.Current is { } pub && IPAddress.TryParse(pub, out var pubIp))
        {
            list.Add(pubIp);
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    list.Add(ua.Address);
                }
            }
        }
        catch (Exception) { /* enumeration is best-effort; the class rules still deny every non-public range */ }

        lock (_ownGate)
        {
            _own = list;
            _ownAtUtc = DateTime.UtcNow;
        }

        return list;
    }

    private void InvalidateOwnAddresses()
    {
        lock (_ownGate)
        {
            _own = null;
        }
    }

    // ---- persistence -----------------------------------------------------------------------

    private StoredFile Load()
    {
        if (!File.Exists(_path))
        {
            return new StoredFile(); // a fresh install: defaults, written on the first change
        }

        StoredFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(_path), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            Log(LogLevel.Warn, $"[proxy] {FileName} is unreadable ({ex.Message}) — using defaults (proxy off)");
            return new StoredFile();
        }

        if (file is null)
        {
            Log(LogLevel.Warn, $"[proxy] {FileName} is empty — using defaults (proxy off)");
            return new StoredFile();
        }

        if (file.Port is < MinPort or > MaxPort)
        {
            Log(LogLevel.Warn, $"[proxy] {FileName}: port {file.Port} is out of range — using {ProxyConfig.DefaultPort}");
            file.Port = ProxyConfig.DefaultPort;
        }

        if (file.Enabled && (string.IsNullOrEmpty(file.Username) || file.Password is null))
        {
            Log(LogLevel.Warn, $"[proxy] {FileName}: enabled without credentials — proxy off");
            file.Enabled = false;
        }

        file.AllowedDevices = NormalizeDevices(file.AllowedDevices ?? []);
        return file;
    }

    /// <summary>Atomic tmp+move like the other stores; the file holds the password hash, so it is created 0600 on Unix.</summary>
    private void Persist(StoredFile file)
    {
        var tmp = _path + TmpSuffix;
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var writer = new StreamWriter(tmp, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options))
        {
            writer.Write(JsonSerializer.Serialize(file, Json) + "\n");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // a stale tmp keeps its old mode
        }

        File.Move(tmp, _path, overwrite: true);
    }

    private static List<string> NormalizeDevices(IEnumerable<string> devices) =>
        [.. devices.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().ToLowerInvariant()).Distinct()];

    private static ProxyConfig Snapshot(StoredFile f) =>
        new(f.Enabled, f.Port, f.Username, f.Password, f.AllowMode, [.. f.AllowedDevices]);

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);
}
