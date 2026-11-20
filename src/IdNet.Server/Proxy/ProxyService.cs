using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Coordination;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using IdNet.Server.Net;

namespace IdNet.Server.Proxy;

/// <summary>The slice of <see cref="EmbeddedServerNode"/> the proxy depends on — its startup barrier, state, node id and
/// overlay-IP reassignment event. A seam so tests drive the lifecycle without a TUN.</summary>
public sealed record ProxyNodeSource(Task Startup, Func<ServerNodeState.View> State, Func<string?> NodeIdHex, Action<Action<IPAddress>> SubscribeOverlayIpChanged)
{
    public static ProxyNodeSource From(EmbeddedServerNode node) =>
        new(node.Startup, () => node.State.Current, () => node.NodeIdHex, h => node.OverlayIpChanged += h);
}

/// <summary>The server's proxies on its mesh IP (plan server-socks5-proxy + server-http-proxy): owns proxy.json
/// (persisted like <see cref="Backup.BackupService"/> — atomic tmp+move, 0600), the PBKDF2 password and its
/// verified-credential cache, the device gate (source overlay IP → registry device, evaluated per connection) and the
/// live listeners — a SOCKS5 server (<c>Enabled</c>) and an HTTP forward proxy (<c>HttpEnabled</c>), independent toggles
/// on their own ports. The listeners bind ONLY <c>&lt;server node overlay ip&gt;:&lt;port&gt;</c>: each starts once the
/// embedded server node is Up and its protocol is enabled, follows <c>OverlayIpChanged</c>, and every config change is
/// applied live (start / stop / rebind per listener; a password or allow-list change only affects new connections).
/// Never fatal — bind failures land in <see cref="Status"/> and the log.</summary>
public sealed class ProxyService : IAsyncDisposable
{
    public const int DefaultIterations = 210_000;
    public const int MinPasswordLength = 12;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;
    private const int MaxCredentialBytes = 255; // RFC 1929: one length byte each for username and password
    private const int SaltBytes = 16;   // the ONLY shape HashPassword produces — #277: a file that claims anything else is corrupt, never a credential
    private const int HashBytes = 32;
    private const int MinPbkdf2Iterations = 1_000; // inclusive: the test fixtures pin 1000 (production 210_000); a future parameter bump is a separate change (#277)
    private const int MaxPbkdf2Iterations = 5_000_000; // the cost ceiling one SYNCHRONOUS verify may be burned for — int.MaxValue was ~207 s of CPU per attempt
    private const string FileName = "proxy.json";
    private const string ServerNodeName = "server"; // EmbeddedServerNode's device name (collision self-name: "server-<8 hex>")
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
        public bool HttpEnabled { get; set; }
        public int HttpPort { get; set; } = ProxyConfig.DefaultHttpPort;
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
    private ProxyNodeSource? _serverNode;
    private Socks5Server? _server;     // the SOCKS5 listener (config.Enabled) — null when not bound
    private HttpProxyServer? _httpServer; // the HTTP forward proxy (config.HttpEnabled) — null when not bound
    private string? _unavailableReason; // why NO enabled protocol is listening ("waiting…" / bind failures, joined)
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

    /// <summary>listening (one or both listeners bound, with their endpoints + connection counts) | stopped (neither
    /// protocol enabled) | unavailable (≥1 enabled, none bound — why). The reason is the joined per-protocol failure /
    /// waiting message recorded by the last apply.</summary>
    public ProxyStatus Status
    {
        get
        {
            lock (_gate)
            {
                var listeners = new List<ProxyListener>();
                if (_server is { } s)
                {
                    listeners.Add(new ProxyListener("socks5", s.LocalEndPoint.ToString(), s.ActiveConnections));
                }

                if (_httpServer is { } h)
                {
                    listeners.Add(new ProxyListener("http", h.LocalEndPoint.ToString(), h.ActiveConnections));
                }

                return listeners.Count > 0
                    ? new(ProxyStatus.Listening, null, listeners)
                    : _file.Enabled || _file.HttpEnabled
                        ? new(ProxyStatus.Unavailable, _unavailableReason ?? "waiting for the embedded server node", [])
                        : new(ProxyStatus.Stopped, null, []);
            }
        }
    }

    /// <summary>PBKDF2 derivations performed by the verifier so far — tests observe the verified-credential cache.</summary>
    internal int Pbkdf2Derivations => Volatile.Read(ref _pbkdf2Derivations);

    // ---- config ----------------------------------------------------------------------------

    /// <summary>Partial update: nulls keep the current values; a non-null <paramref name="password"/> sets a new one
    /// (and clears the credential cache); an empty <paramref name="username"/> clears it. Throws ArgumentException
    /// (the API maps it to 400): either port outside 1024..65535 or one of the server's own ports, both protocols on
    /// the same port, a password shorter than 12 characters, a credential longer than 255 bytes, or enabling either
    /// protocol without a username + password. Persists, then applies live.</summary>
    public ProxyConfig UpdateConfig(bool? enabled = null, int? port = null, string? username = null, string? password = null,
        ProxyAllowMode? allowMode = null, IReadOnlyList<string>? allowedDevices = null, bool? httpEnabled = null, int? httpPort = null)
    {
        if (port is int p)
        {
            ValidatePort(p);
        }

        if (httpPort is int hp)
        {
            ValidatePort(hp);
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

        bool wasEnabled, isEnabled, wasHttpEnabled, isHttpEnabled;
        lock (_gate)
        {
            var next = new StoredFile
            {
                Enabled = enabled ?? _file.Enabled,
                Port = port ?? _file.Port,
                HttpEnabled = httpEnabled ?? _file.HttpEnabled,
                HttpPort = httpPort ?? _file.HttpPort,
                Username = username is null ? _file.Username : (username.Trim() is { Length: > 0 } u ? u : null),
                Password = newHash ?? _file.Password,
                AllowMode = allowMode ?? _file.AllowMode,
                AllowedDevices = allowedDevices is null ? _file.AllowedDevices : NormalizeDevices(allowedDevices),
            };
            if (next.Port == next.HttpPort)
            {
                throw new ArgumentException("the socks5 and the http listener cannot share a port");
            }

            if ((next.Enabled || next.HttpEnabled) && (next.Username is null || next.Password is null))
            {
                throw new ArgumentException("enabling the proxy requires a username and a password");
            }

            wasEnabled = _file.Enabled;
            isEnabled = next.Enabled;
            wasHttpEnabled = _file.HttpEnabled;
            isHttpEnabled = next.HttpEnabled;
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

        if (wasHttpEnabled != isHttpEnabled)
        {
            Log(LogLevel.Info, $"[proxy] http {(isHttpEnabled ? "enabled" : "disabled")} from the web ui");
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

    /// <summary>Join-link re-issue support (#197): moves a device's <c>selected</c>-mode allow-list entry from its old node
    /// id to the rotated one, persisting only when the old id was actually listed (a no-op never rewrites the file).
    /// Called from the host's identity-rotation wiring; live listeners need no restart — the gate reads the list per
    /// connection. Returns true when the file was rewritten.</summary>
    public bool ReplaceAllowedDeviceNodeId(string oldNodeIdHex, string newNodeIdHex)
    {
        if (string.IsNullOrWhiteSpace(oldNodeIdHex) || string.IsNullOrWhiteSpace(newNodeIdHex))
        {
            return false;
        }

        var oldId = oldNodeIdHex.Trim().ToLowerInvariant();
        var newId = newNodeIdHex.Trim().ToLowerInvariant();
        lock (_gate)
        {
            if (!_file.AllowedDevices.Contains(oldId, StringComparer.Ordinal))
            {
                return false;
            }

            var next = new StoredFile
            {
                Enabled = _file.Enabled,
                Port = _file.Port,
                HttpEnabled = _file.HttpEnabled,
                HttpPort = _file.HttpPort,
                Username = _file.Username,
                Password = _file.Password,
                AllowMode = _file.AllowMode,
                AllowedDevices = NormalizeDevices(_file.AllowedDevices.Select(d => d == oldId ? newId : d)),
            };
            Persist(next);
            _file = next;
            Log(LogLevel.Info, $"[proxy] allow-list entry moved from node {oldId[..Math.Min(8, oldId.Length)]} to {newId[..Math.Min(8, newId.Length)]} (join link re-issued)");
            return true;
        }
    }

    // ---- lifecycle -------------------------------------------------------------------------

    /// <summary>Production wiring: follow the embedded server node (see the seam overload).</summary>
    public Task AttachServerNode(EmbeddedServerNode node, CancellationToken ct = default) => AttachServerNode(ProxyNodeSource.From(node), ct);

    /// <summary>Waits (in background) for the server node's startup to settle, then applies the config — binding when the
    /// node is Up and the proxy enabled — and rebinds on every overlay-IP reassignment. The returned task completes after
    /// that first apply (tests await it; Program fire-and-forgets it). Cancelled ⇒ nothing is bound.</summary>
    public Task AttachServerNode(ProxyNodeSource node, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _serverNode = node;
        }

        node.SubscribeOverlayIpChanged(_ =>
        {
            if (!ct.IsCancellationRequested)
            {
                Apply();
            }
        });
        return Task.Run(async () =>
        {
            try { await node.Startup.ConfigureAwait(false); } catch { /* EmbeddedServerNode never faults — belt against future changes */ }

            if (ct.IsCancellationRequested)
            {
                return; // shutting down: don't bind a listener nobody will close cleanly
            }

            Apply();
        }, ct);
    }

    /// <summary>Brings both listeners in line with the config and the server node: each protocol starts, stops or rebinds
    /// (ip or port moved) independently; a listener already on its desired endpoint keeps running — live relays survive
    /// credential and allow-list edits. Serialized; never throws.</summary>
    public void Apply()
    {
        lock (_applyGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            ProxyNodeSource? node;
            bool enabled, httpEnabled;
            int port, httpPort;
            Socks5Server? socksCurrent;
            HttpProxyServer? httpCurrent;
            lock (_gate)
            {
                node = _serverNode;
                enabled = _file.Enabled;
                httpEnabled = _file.HttpEnabled;
                port = _file.Port;
                httpPort = _file.HttpPort;
                socksCurrent = _server;
                httpCurrent = _httpServer;
            }

            IPEndPoint? desiredSocks = null, desiredHttp = null;
            var reasons = new List<string>();
            if (enabled || httpEnabled)
            {
                if (node is null)
                {
                    reasons.Add("waiting for the embedded server node");
                }
                else
                {
                    var view = node.State();
                    if (view.Status == ServerNodeStatus.Up && view.OverlayIp is { } ip)
                    {
                        desiredSocks = new IPEndPoint(ip, port);
                        desiredHttp = new IPEndPoint(ip, httpPort);
                    }
                    else
                    {
                        reasons.Add(view.Status == ServerNodeStatus.Starting
                            ? "the embedded server node is starting"
                            : $"the embedded server node is unavailable{(view.Reason is { } r ? $": {r}" : "")}");
                    }
                }
            }

            // socks5: keep when already on the desired endpoint, otherwise stop and (if enabled) rebind — failures land in reasons
            if (!(socksCurrent is not null && enabled && desiredSocks is not null && socksCurrent.LocalEndPoint.Equals(desiredSocks)))
            {
                if (socksCurrent is not null)
                {
                    lock (_gate)
                    {
                        _server = null;
                    }

                    socksCurrent.DisposeAsync().AsTask().GetAwaiter().GetResult(); // logs "stopped listening"
                }

                if (enabled && desiredSocks is not null)
                {
                    try
                    {
                        var server = new Socks5Server(desiredSocks, _socksOptions, AuthorizeSource,
                            (u, pw) => ValueTask.FromResult(VerifyCredentials(u, pw)), _filter, _log, _allowLoopbackTests); // logs "listening on"
                        lock (_gate)
                        {
                            _server = server;
                        }
                    }
                    catch (Exception ex)
                    {
                        reasons.Add($"cannot bind socks5 on {desiredSocks}: {ex.Message}");
                        Log(LogLevel.Error, $"[proxy] cannot bind socks5 on {desiredSocks}: {ex.Message}");
                    }
                }
            }

            // http: the same shape for the second listener — its own counters and lockout table live inside HttpProxyServer
            if (!(httpCurrent is not null && httpEnabled && desiredHttp is not null && httpCurrent.LocalEndPoint.Equals(desiredHttp)))
            {
                if (httpCurrent is not null)
                {
                    lock (_gate)
                    {
                        _httpServer = null;
                    }

                    httpCurrent.DisposeAsync().AsTask().GetAwaiter().GetResult(); // logs "stopped listening"
                }

                if (httpEnabled && desiredHttp is not null)
                {
                    try
                    {
                        var server = new HttpProxyServer(desiredHttp, _socksOptions, AuthorizeSource,
                            (u, pw) => ValueTask.FromResult(VerifyCredentials(u, pw)), _filter, _log, _allowLoopbackTests); // logs "listening on"
                        lock (_gate)
                        {
                            _httpServer = server;
                        }
                    }
                    catch (Exception ex)
                    {
                        reasons.Add($"cannot bind http on {desiredHttp}: {ex.Message}");
                        Log(LogLevel.Error, $"[proxy] cannot bind http on {desiredHttp}: {ex.Message}");
                    }
                }
            }

            lock (_gate)
            {
                _unavailableReason = reasons.Count > 0 ? string.Join("; ", reasons) : null;
            }
        }
    }

    /// <summary>Stops both listeners (closing every relay) and detaches from the address feed.</summary>
    public async ValueTask DisposeAsync()
    {
        Socks5Server? server;
        HttpProxyServer? httpServer;
        lock (_applyGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                server = _server;
                httpServer = _httpServer;
                _server = null;
                _httpServer = null;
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

        if (httpServer is not null)
        {
            await httpServer.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ---- gates -----------------------------------------------------------------------------

    /// <summary>The device gate (per connection, before any auth): the source overlay IP must belong to a live
    /// member (or a persisted assignment), whose record exists and is not revoked, that is not the embedded node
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

        ProxyNodeSource? node;
        ProxyAllowMode mode;
        List<string> allowed;
        lock (_gate)
        {
            node = _serverNode;
            mode = _file.AllowMode;
            allowed = _file.AllowedDevices;
        }

        if (IsServerNode(record, node))
        {
            return null;
        }

        if (mode == ProxyAllowMode.Selected && !allowed.Contains(nodeId, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        return new Socks5Peer(nodeId, record.Name);
    }

    private static readonly System.Text.RegularExpressions.Regex SuffixForm = new(@"^server-[0-9a-f]{8}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The server node's own connections must never proxy themselves: node id match (the authoritative wire
    /// identity), or the base name exactly, or the suffixed self-name form <c>server-&lt;8 hex&gt;</c>. A broad
    /// <c>server-</c> prefix match would swallow a user device like <c>server-room</c> — the suffix form is deliberate.</summary>
    private static bool IsServerNode(ClientEntry record, ProxyNodeSource? node) =>
        string.Equals(record.NodeIdHex, node?.NodeIdHex(), StringComparison.OrdinalIgnoreCase)
        || string.Equals(record.Name, ServerNodeName, StringComparison.OrdinalIgnoreCase)
        || SuffixForm.IsMatch(record.Name);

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

        // #277: the depth guard behind the load gate — a corrupt shape never starts a derivation (no CPU burn, no
        // empty-vs-empty compare that said "true"), whatever path handed this file to _file.
        if (!HasCredentialShape(stored))
        {
            return false;
        }

        Interlocked.Increment(ref _pbkdf2Derivations);
        bool passOk;
        try
        {
            var salt = Convert.FromBase64String(stored.SaltB64);
            var expected = Convert.FromBase64String(stored.HashB64);

            // #277: the depth guard behind the load gate — never reach the comparison whose empty-vs-empty case said
            // "true" (and never hand Pbkdf2 a hand-edited dkLen/iteration count).
            if (salt.Length != SaltBytes || expected.Length != HashBytes
                || stored.Iterations < MinPbkdf2Iterations || stored.Iterations > MaxPbkdf2Iterations)
            {
                return false;
            }

            var derived = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, stored.Iterations, HashAlgorithmName.SHA256, expected.Length);
            passOk = CryptographicOperations.FixedTimeEquals(derived, expected);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or ArgumentOutOfRangeException)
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

        if (file.HttpPort is < MinPort or > MaxPort)
        {
            Log(LogLevel.Warn, $"[proxy] {FileName}: httpPort {file.HttpPort} is out of range — using {ProxyConfig.DefaultHttpPort}");
            file.HttpPort = ProxyConfig.DefaultHttpPort;
        }

        if ((file.Enabled || file.HttpEnabled) && (string.IsNullOrEmpty(file.Username) || file.Password is null))
        {
            Log(LogLevel.Warn, $"[proxy] {FileName}: enabled without credentials — proxy off");
            file.Enabled = false;
            file.HttpEnabled = false;
        }

        // #277: the shape gate. An empty/whitespace hash decoded to zero bytes, Pbkdf2(dkLen=0) returned an empty span
        // and FixedTimeEquals(empty, empty) authenticated the username ALONE; an unbounded iterations made every attempt
        // a synchronous CPU burn. One place reasons about the shape: a corrupt one is the same "proxy off" degradation.
        if (file.Password is not null && !HasCredentialShape(file.Password))
        {
            Log(LogLevel.Warn, $"[proxy] {FileName}: credential shape invalid (want {SaltBytes}-byte salt, {HashBytes}-byte hash, iterations {MinPbkdf2Iterations}..{MaxPbkdf2Iterations}) — proxy off");
            file.Enabled = false;
            file.HttpEnabled = false;
        }

        file.AllowedDevices = NormalizeDevices(file.AllowedDevices ?? []);
        return file;
    }

    /// <summary>Whether <paramref name="stored"/> is the exact shape <see cref="HashPassword"/> writes: 16-byte salt,
    /// 32-byte hash (base64 decodes — whitespace-only is empty, and a non-base64 is corrupt), iterations inside the
    /// bounded range. False is never a credential: not at load, not in verify.</summary>
    private static bool HasCredentialShape(ProxyPasswordHash stored)
    {
        if (stored.Iterations < MinPbkdf2Iterations || stored.Iterations > MaxPbkdf2Iterations)
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(stored.SaltB64).Length == SaltBytes
                && Convert.FromBase64String(stored.HashB64).Length == HashBytes;
        }
        catch (FormatException)
        {
            return false; // hand-edited non-base64 is the same corrupt-file case
        }
    }

    /// <summary>The shared secret writer (#211): stale tmp deleted, the file BORN 0600 on Unix (a planted 0644 tmp cannot keep its
    /// mode — the old FileMode.Create+chmod-after order let it), published by an atomic tmp+move like the other stores. The file holds the password hash.</summary>
    private void Persist(StoredFile file) =>
        ServiceFiles.WriteSecretFile(_path, JsonSerializer.Serialize(file, Json) + "\n");

    private static List<string> NormalizeDevices(IEnumerable<string> devices) =>
        [.. devices.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().ToLowerInvariant()).Distinct()];

    private static ProxyConfig Snapshot(StoredFile f) =>
        new(f.Enabled, f.Port, f.HttpEnabled, f.HttpPort, f.Username, f.Password, f.AllowMode, [.. f.AllowedDevices]);

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);
}
