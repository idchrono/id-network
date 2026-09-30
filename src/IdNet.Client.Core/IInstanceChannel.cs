namespace IdNet.Client;

/// <summary>The single-instance control channel (plan join-links, deep-link phase). The <c>idnet://</c> URL-scheme
/// handler spawns a SECOND process, so exactly one process may own the app: the owner binds its endpoint and a
/// second process that carries a URL (deep link / <c>--config URL</c>) sends it over the channel and exits 0 (the
/// running instance imports it); a second process without a URL exits with a clear "already running" error instead
/// of an adapter/port clash. Protocol: one UTF-8 line (the URL, ≤ <see cref="InstanceChannels.MaxUrlBytes"/> bytes)
/// per connection, no reply — identical on every platform.</summary>
public interface IInstanceChannel : IDisposable
{
    /// <summary>True when THIS process owns the instance (<see cref="TryBind"/> won).</summary>
    bool OwnsInstance { get; }

    /// <summary>Raised on the owning process when a second process hands a URL. The owner fetches + imports it
    /// (never auto-connects — a hand-off must not yank a live session).</summary>
    event Action<string>? UrlReceived;

    /// <summary>Attempts to become the owner. Idempotent: a live instance wins, stale state from a crashed one is
    /// taken over.</summary>
    void TryBind();

    /// <summary>Sends a URL to the running instance (the second process's hand-off). Throws when no instance is
    /// listening (the caller then reports "not running").</summary>
    void SendUrl(string url);
}

/// <summary>Picks the channel implementation for this OS and holds the protocol limit both share.</summary>
public static class InstanceChannels
{
    /// <summary>The hand-off carries one UTF-8 line per connection — URLs longer than this are refused up front so a
    /// peer can never overflow either endpoint's read buffer.</summary>
    public const int MaxUrlBytes = 4096;

    /// <summary><see cref="WinInstanceChannel"/> (named pipe) on Windows, <see cref="UnixInstanceChannel"/>
    /// (AF_UNIX socket) everywhere else — .NET implements both natively per platform.</summary>
    public static IInstanceChannel Create() => OperatingSystem.IsWindows() ? new WinInstanceChannel() : new UnixInstanceChannel();
}
