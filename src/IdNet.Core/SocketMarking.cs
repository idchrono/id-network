using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

namespace IdNet.Core;

/// <summary>SO_MARK stamping (Linux) for policy-routing marks. The public <c>Socket</c> API exposes no SO_MARK,
/// so this goes straight to setsockopt through the internal socket handle (the same stable pinned-TFM seam
/// <see cref="MeshNode"/> needs for full-tunnel loop-avoidance). Best-effort: without CAP_NET_ADMIN the kernel
/// refuses the mark and the caller falls back to unmarked sockets — <paramref name="diag"/> gets one line.</summary>
public static class SocketMarking
{
    private const int SolSocket = 1; // SOL_SOCKET
    private const int SoMark = 36;   // SO_MARK (Linux)
    private const int SoBindToDevice = 25; // SO_BINDTODEVICE (Linux)

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int sockfd, int level, int optname, ref int optval, uint optlen);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int sockfd, int level, int optname, byte[] optval, uint optlen);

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

    /// <summary>Binds a socket to a specific network interface using SO_BINDTODEVICE (Linux). Used by chain
    /// connections to route hop N+1's traffic through hop N's TUN device. Returns true on success.</summary>
    public static bool TryBindToDevice(Socket socket, string deviceName, Action<string>? diag = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            diag?.Invoke("SO_BINDTODEVICE is Linux-only");
            return false;
        }
        try
        {
            const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
            object? raw = typeof(Socket).GetProperty("InternalSafeHandle", NP)?.GetValue(socket)
                ?? typeof(Socket).GetField("_handle", NP)?.GetValue(socket);
            if (raw is not SafeHandle sh || sh.IsInvalid)
            {
                diag?.Invoke("SO_BINDTODEVICE: could not resolve the socket handle");
                return false;
            }
            int fd = checked((int)(nint)sh.DangerousGetHandle());
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(deviceName);
            if (setsockopt(fd, SolSocket, SoBindToDevice, nameBytes, (uint)nameBytes.Length) != 0)
            {
                diag?.Invoke($"SO_BINDTODEVICE '{deviceName}' failed (errno {Marshal.GetLastWin32Error()}) — needs CAP_NET_RAW or root");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            diag?.Invoke($"SO_BINDTODEVICE failed: {ex.Message}");
            return false;
        }
    }
}
