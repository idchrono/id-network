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

    /// <summary>Host opt-in for the single-instance control channel. Null (every desktop run, which behaves exactly
    /// as before) decides automatically from the OS: on Android the channel is inert by default — AF_UNIX works there,
    /// but the app process is already single-instance by construction (<c>VpnService</c> owns it), no second process
    /// ever starts to hand off a URL (deep links arrive as intents to the running instance), and binding ctl.sock
    /// would only litter private storage (plan android-web-ui-parity task 01). An Android host that really wants the
    /// channel sets true; a test or exotic host forces false.</summary>
    public static bool? Enabled { get; set; }

    /// <summary><see cref="WinInstanceChannel"/> (named pipe) on Windows, <see cref="UnixInstanceChannel"/>
    /// (AF_UNIX socket) everywhere else — .NET implements both natively per platform — or an inert channel when the
    /// decision says the host runs alone (Android default, see <see cref="Enabled"/>).</summary>
    public static IInstanceChannel Create() =>
        UseChannelFor(Enabled, OperatingSystem.IsAndroid())
            ? OperatingSystem.IsWindows() ? new WinInstanceChannel() : new UnixInstanceChannel()
            : new InertInstanceChannel();

    /// <summary>The pure half of <see cref="Create"/>: explicit host opt-in wins, otherwise every OS but Android
    /// gets the channel. Split out so tests pin all four shapes without a device (same pattern as
    /// <c>ClientHost.TokenFileActionFor</c>).</summary>
    internal static bool UseChannelFor(bool? enabled, bool isAndroid) => enabled ?? !isAndroid;
}

/// <summary>A single-instance channel that does nothing (<see cref="InstanceChannels.Enabled"/>, plan
/// android-web-ui-parity task 01): reports this process as the owner so hosts run their normal startup path, binds
/// no endpoint and never raises <see cref="UrlReceived"/>; <see cref="SendUrl"/> explains why it cannot deliver.</summary>
public sealed class InertInstanceChannel : IInstanceChannel
{
    /// <inheritdoc />
    public bool OwnsInstance => true;

    /// <inheritdoc />
    public event Action<string>? UrlReceived
    {
        add { } // can never fire — there is no listener behind an inert channel
        remove { }
    }

    /// <inheritdoc />
    public void TryBind() { }

    /// <inheritdoc />
    public void SendUrl(string url) => throw new InvalidOperationException(
        "the single-instance control channel is disabled on this platform (InstanceChannels.Enabled = false)");

    /// <inheritdoc />
    public void Dispose() { }
}
