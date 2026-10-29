using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

namespace IdNet.Core.Net;

/// <summary>SO_MARK stamping (Linux) for policy-routing marks. The public <c>Socket</c> API exposes no SO_MARK,
/// so this goes straight to setsockopt through the internal socket handle (the same stable pinned-TFM seam
/// <see cref="MeshNode"/> needs for full-tunnel loop-avoidance). Best-effort: without CAP_NET_ADMIN the kernel
/// refuses the mark and the caller falls back to unmarked sockets — <paramref name="diag"/> gets one line.</summary>
public static class SocketMarking
{
    private const int SolSocket = 1; // SOL_SOCKET
    private const int SoMark = 36;   // SO_MARK (Linux)

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int sockfd, int level, int optname, ref int optval, uint optlen);

    /// <summary>True when the mark was applied; false when it could not be (non-Linux, no CAP_NET_ADMIN, ...).</summary>
    public static bool TryMark(Socket socket, int mark, Action<string>? diag = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            diag?.Invoke($"SO_MARK is Linux-only — the {mark:x} mark will not apply on this platform");
            return false;
        }
        try
        {
            // .NET exposes no public fd; read the internal socket handle (stable for this pinned TFM) to call setsockopt.
            const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
            object? raw = typeof(Socket).GetProperty("InternalSafeHandle", NP)?.GetValue(socket)
                ?? typeof(Socket).GetField("_handle", NP)?.GetValue(socket);
            if (raw is not SafeHandle sh || sh.IsInvalid)
            {
                diag?.Invoke("SO_MARK: could not resolve the socket handle — mark not applied");
                return false;
            }
            int fd = checked((int)(nint)sh.DangerousGetHandle()), len = sizeof(int);
            if (setsockopt(fd, SolSocket, SoMark, ref mark, (uint)len) != 0)
            {
                diag?.Invoke($"SO_MARK {mark:x} refused by the kernel (errno {Marshal.GetLastWin32Error()}) — needs CAP_NET_ADMIN");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            diag?.Invoke($"SO_MARK failed: {ex.Message}");
            return false;
        }
    }

    private const int IpProtoIp = 0;  // IPPROTO_IP
    private const int IpBoundIf = 25; // IP_BOUND_IF (Darwin netinet/in.h)

    /// <summary>The macOS sibling of <see cref="TryMark"/> (plan macos-app-groups): scopes <paramref name="socket"/> to the
    /// interface with index <paramref name="ifIndex"/> (<c>setsockopt(IPPROTO_IP, IP_BOUND_IF)</c>), so Darwin's scoped
    /// routing sends it out that interface and ignores the utun <c>/1</c> split. Call before connect / bind. Same handle seam
    /// as <see cref="TryMark"/>; true when applied, false off-macOS or when the kernel refuses (<paramref name="diag"/> gets
    /// one line).</summary>
    public static bool TryBindInterface(Socket socket, int ifIndex, Action<string>? diag = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            diag?.Invoke($"IP_BOUND_IF is macOS-only — interface {ifIndex} will not apply on this platform");
            return false;
        }
        try
        {
            const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
            object? raw = typeof(Socket).GetProperty("InternalSafeHandle", NP)?.GetValue(socket)
                ?? typeof(Socket).GetField("_handle", NP)?.GetValue(socket);
            if (raw is not SafeHandle sh || sh.IsInvalid)
            {
                diag?.Invoke("IP_BOUND_IF: could not resolve the socket handle — interface not bound");
                return false;
            }
            int fd = checked((int)(nint)sh.DangerousGetHandle()), len = sizeof(int);
            if (setsockopt(fd, IpProtoIp, IpBoundIf, ref ifIndex, (uint)len) != 0)
            {
                diag?.Invoke($"IP_BOUND_IF {ifIndex} refused by the kernel (errno {Marshal.GetLastWin32Error()})");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            diag?.Invoke($"IP_BOUND_IF failed: {ex.Message}");
            return false;
        }
    }
}
