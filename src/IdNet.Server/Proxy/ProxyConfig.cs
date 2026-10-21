namespace IdNet.Server.Proxy;

/// <summary>Which mesh devices may use the proxy: every active member, or only the ones in
/// <see cref="ProxyConfig.AllowedDevices"/>.</summary>
public enum ProxyAllowMode { All, Selected }

/// <summary>The proxy password as stored in proxy.json — PBKDF2-SHA256 over a random 16-byte salt, 32-byte hash, the
/// iteration count persisted with it (so a future default bump keeps old hashes verifiable). Never the plaintext.</summary>
public sealed record ProxyPasswordHash(string SaltB64, string HashB64, int Iterations);

/// <summary>The persisted proxy settings (proxy.json in the data dir). <see cref="AllowedDevices"/> holds node ids
/// (NodeIdHex) and only matters in <see cref="ProxyAllowMode.Selected"/> mode.</summary>
public sealed record ProxyConfig(bool Enabled, int Port, string? Username, ProxyPasswordHash? Password, ProxyAllowMode AllowMode, IReadOnlyList<string> AllowedDevices)
{
    public const int DefaultPort = 1080;

    /// <summary>A fresh install: disabled, port 1080, every device allowed, no credentials.</summary>
    public static ProxyConfig Default { get; } = new(false, DefaultPort, null, null, ProxyAllowMode.All, []);
}

/// <summary>What the proxy is doing right now — read by the admin API. <see cref="State"/> is
/// <c>listening</c> | <c>stopped</c> | <c>unavailable</c>; <see cref="Endpoint"/> is <c>ip:port</c> while listening;
/// <see cref="Reason"/> explains <c>unavailable</c>.</summary>
public sealed record ProxyStatus(string State, string? Endpoint, string? Reason, int ActiveConnections)
{
    public const string Listening = "listening";
    public const string Stopped = "stopped";
    public const string Unavailable = "unavailable";
}
