using System.Net.Sockets;
using System.Text;

namespace IdNet.Desktop;

/// <summary>Single-instance control socket (plan join-links, deep-link phase). The <c>idnet://</c> URL-scheme
/// handler spawns a SECOND process, so exactly one process may own the app: the owner binds
/// <c>~/.config/idnet/ctl.sock</c>, and a second process that carries a URL (deep link / <c>--config URL</c>)
/// sends it over the socket and exits 0 (the running instance imports it); a second process without a URL
/// exits with a clear "already running" error instead of the old TUN/port clash. Protocol: one UTF-8 line
/// (the URL, ≤ 4 KB) per connection, no reply. The socket is unlinked on clean shutdown; a crash leaves at
/// most a stale file, which the next start probes (a live listener accepts the probe) and replaces.</summary>
public sealed class InstanceSocket : IDisposable
{
    public const int MaxUrlBytes = 4096;

    private readonly object _gate = new();
    private Socket? _listener;

    public string SocketPath { get; }

    /// <summary>True when THIS process owns the instance (bound the socket).</summary>
    public bool OwnsInstance { get; private set; }

    /// <summary>Raised on the owning process when a second process hands a URL. The owner fetches + imports it
    /// (never auto-connects — a hand-off must not yank a live session).</summary>
    public event Action<string>? UrlReceived;

    public InstanceSocket(string? socketPath = null)
    {
        SocketPath = socketPath ?? DefaultSocketPath();
    }

    /// <summary><c>~/.config/idnet/ctl.sock</c> (honors XDG_CONFIG_HOME).</summary>
    public static string DefaultSocketPath()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = string.IsNullOrWhiteSpace(configHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : configHome;
        return Path.Combine(baseDir, "idnet", "ctl.sock");
    }

    /// <summary>Attempts to become the owner. Idempotent: a live instance wins, a stale socket (crashed
    /// instance — nothing answers the probe) is replaced.</summary>
    public void TryBind()
    {
        lock (_gate)
        {
            if (File.Exists(SocketPath) && LiveInstanceAt(SocketPath)) return;
            try { Directory.CreateDirectory(Path.GetDirectoryName(SocketPath)!); } catch { /* raced with another start */ }
            try { File.Delete(SocketPath); } catch { /* gone in the meantime */ }
            try
            {
                var l = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                l.Bind(new UnixDomainSocketEndPoint(SocketPath));
                l.Listen(8);
                _listener = l;
                OwnsInstance = true;
                _ = Task.Run(AcceptLoopAsync);
            }
            catch (SocketException) { /* lost the bind race to a concurrent start — the other instance owns it */ }
        }
    }

    /// <summary>Sends a URL to the running instance (the second process's hand-off). Throws when no instance
    /// is listening (the caller then reports "not running").</summary>
    public static void SendUrl(string socketPath, string url)
    {
        if (url.Length > MaxUrlBytes) throw new ArgumentException($"url is too long to hand off (max {MaxUrlBytes} chars)");
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath)).Wait(cts.Token);
        client.SendAsync(Encoding.UTF8.GetBytes(url + "\n"), SocketFlags.None).Wait(cts.Token);
    }

    /// <summary>Stops the listener and unlinks the socket (best effort — the next start re-probes either way).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            try { _listener?.Close(); } catch { /* shutting down anyway */ }
            _listener = null;
            try { File.Delete(SocketPath); } catch { /* best effort */ }
        }
    }

    private static bool LiveInstanceAt(string path)
    {
        try
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            probe.ConnectAsync(new UnixDomainSocketEndPoint(path)).Wait(cts.Token);
            return true;
        }
        catch { return false; } // nothing listening -> stale file from a crashed instance
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            Socket conn;
            try { conn = await _listener!.AcceptAsync(); }
            catch { break; } // listener closed (shutdown) or the connection died before accept
            _ = Task.Run(() => HandleConnectionAsync(conn));
        }
    }

    private async Task HandleConnectionAsync(Socket conn)
    {
        using (conn)
        {
            try
            {
                var buf = new byte[MaxUrlBytes];
                var n = await conn.ReceiveAsync(buf, SocketFlags.None);
                if (n is <= 0 or > MaxUrlBytes) return;
                var url = Encoding.UTF8.GetString(buf, 0, n).Trim('\r', '\n');
                if (url.Length > 0) UrlReceived?.Invoke(url);
            }
            catch { /* peer vanished mid-handshake — nothing to do */ }
        }
    }
}
