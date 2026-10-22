namespace IdNet.Server.Proxy;

/// <summary>Which mesh devices may use the proxy: every active member, or only the ones in
/// <see cref="ProxyConfig.AllowedDevices"/>.</summary>
public enum ProxyAllowMode { All, Selected }

/// <summary>The proxy password as stored in proxy.json — PBKDF2-SHA256 over a random 16-byte salt, 32-byte hash, the
/// iteration count persisted with it (so a future default bump keeps old hashes verifiable). Never the plaintext.</summary>
public sealed record ProxyPasswordHash(string SaltB64, string HashB64, int Iterations);

/// <summary>The persisted proxy settings (proxy.json in the data dir). The two protocols are independent toggles:
/// SOCKS5 binds when <see cref="Enabled"/>, HTTP when <see cref="HttpEnabled"/> — each on its own port of the exit
/// node's overlay IP, credentials required if either is on. <see cref="AllowedDevices"/> holds node ids (NodeIdHex) and
/// only matters in <see cref="ProxyAllowMode.Selected"/> mode.</summary>
public sealed record ProxyConfig(bool Enabled, int Port, bool HttpEnabled, int HttpPort, string? Username, ProxyPasswordHash? Password, ProxyAllowMode AllowMode, IReadOnlyList<string> AllowedDevices)
{
    public const int DefaultPort = 1080;
    public const int DefaultHttpPort = 3128;

    /// <summary>A fresh install: both protocols off, ports 1080/3128, every device allowed, no credentials.</summary>
    public static ProxyConfig Default { get; } = new(false, DefaultPort, false, DefaultHttpPort, null, null, ProxyAllowMode.All, []);
}

/// <summary>One live proxy listener as reported to the admin API: protocol is "socks5" or "http", endpoint is
/// <c>ip:port</c>, activeConnections counts handshaking + relaying connections of THIS listener.</summary>
public sealed record ProxyListener(string Protocol, string Endpoint, int ActiveConnections);

/// <summary>What the proxy is doing right now — read by the admin API. <see cref="State"/> is <c>listening</c> (at least
/// one enabled protocol bound) | <c>stopped</c> (neither enabled) | <c>unavailable</c> (≥1 enabled, none bound);
/// <see cref="Reason"/> explains <c>unavailable</c>; <see cref="Listeners"/> lists every bound listener.</summary>
public sealed record ProxyStatus(string State, string? Reason, IReadOnlyList<ProxyListener> Listeners)
{
    public const string Listening = "listening";
    public const string Stopped = "stopped";
    public const string Unavailable = "unavailable";
}
