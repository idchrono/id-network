using System.Net.Sockets;
using System.Text;
using IdNet.Core.Install;

namespace IdNet.Client;

/// <summary>The Unix half of the single-instance control channel: an AF_UNIX stream socket at
/// <c>~/.config/idnet/ctl.sock</c> (honoring XDG_CONFIG_HOME). The owner binds it, and a second process that carries
/// a URL sends it over the socket and exits 0. The socket is unlinked on clean shutdown; a crash leaves at most a
/// stale file, which the next start probes (a live listener accepts the probe) and replaces.</summary>
public sealed class UnixInstanceChannel : IInstanceChannel
{
    private readonly object _gate = new();
    private Socket? _listener;

    /// <summary>The socket path this channel owns/probes (<see cref="DefaultSocketPath"/> by default).</summary>
    public string SocketPath { get; }

    /// <inheritdoc />
    public bool OwnsInstance { get; private set; }

    /// <inheritdoc />
    public event Action<string>? UrlReceived;

    public UnixInstanceChannel(string? socketPath = null)
    {
        SocketPath = socketPath ?? DefaultSocketPath();
    }

    /// <summary><c>~/.config/idnet/ctl.sock</c> (honors XDG_CONFIG_HOME).</summary>
    public static string DefaultSocketPath() => ConfigPaths.File("ctl.sock");

    /// <inheritdoc />
    public void TryBind()
    {
        lock (_gate)
        {
            if (File.Exists(SocketPath) && LiveInstanceAt(SocketPath))
            {
                return;
            }

            try { ServiceFiles.EnsureDirectory(Path.GetDirectoryName(SocketPath)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } // #211: state dir 0700
            catch { /* raced with another start */ }
            try { File.Delete(SocketPath); } catch { /* gone in the meantime */ }
            try
            {
                var l = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                l.Bind(new UnixDomainSocketEndPoint(SocketPath));
                l.Listen(8);
                _listener = l;
                OwnsInstance = true;
                TightenSocketMode(); // #211: bind first — the file's mode comes from the umask otherwise
                _ = Task.Run(AcceptLoopAsync);
            }
            catch (SocketException) { /* lost the bind race to a concurrent start — the other instance owns it */ }
        }
    }

    /// <summary>Best-effort 0700 on the just-bound socket file: at the process umask mode any local user could hand the
    /// running client an <c>idnet://</c> URL (profile import + activation, #211). A failure (exotic platform, raced
    /// unlinks) degrades to today's mode — the channel must keep working.</summary>
    private void TightenSocketMode()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix mode bits — the Windows channel is a named pipe and never binds here
        }

        try
        {
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // best effort — ownership and URL handoff stand regardless
        }
    }

    /// <inheritdoc />
    public void SendUrl(string url) => SendUrl(SocketPath, url);

    /// <summary>Sends a URL over an AF_UNIX control socket at <paramref name="socketPath"/> (the second process's
    /// hand-off). Throws when no instance is listening.</summary>
    internal static void SendUrl(string socketPath, string url)
    {
        if (url.Length > InstanceChannels.MaxUrlBytes)
        {
            throw new ArgumentException($"url is too long to hand off (max {InstanceChannels.MaxUrlBytes} chars)");
        }

        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath)).Wait(cts.Token);
        client.SendAsync(Encoding.UTF8.GetBytes(url + "\n"), SocketFlags.None).Wait(cts.Token);
    }

    /// <inheritdoc />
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
                var buf = new byte[InstanceChannels.MaxUrlBytes];
                var n = await conn.ReceiveAsync(buf, SocketFlags.None);
                if (n is <= 0 or > InstanceChannels.MaxUrlBytes)
                {
                    return;
                }

                var url = Encoding.UTF8.GetString(buf, 0, n).Trim('\r', '\n');
                if (url.Length > 0)
                {
                    UrlReceived?.Invoke(url);
                }
            }
            catch { /* peer vanished mid-handshake — nothing to do */ }
        }
    }
}
