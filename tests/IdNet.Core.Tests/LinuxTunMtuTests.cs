using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The sysfs MTU probe behind LinuxTun's read-buffer sizing (plan tun-read-buffer-mtu-and-workstation-gc):
/// parse/read helpers exercised against temp files and a missing interface, so no root or real TUN device is needed.
/// The regression it guards: a fixed 65 535-byte read buffer regardless of the interface's actual MTU.</summary>
public class LinuxTunMtuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "idnet-mtu-tests-" + Guid.NewGuid().ToString("N"));

    public LinuxTunMtuTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string WriteMtuFile(string content)
    {
        var path = Path.Combine(_dir, "mtu");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryReadMtuFile_ParsesPlainSysfsContent()
    {
        // sysfs hands back the number with a trailing newline
        Assert.True(LinuxTun.TryReadMtuFile(WriteMtuFile("1400\n"), out var mtu));
        Assert.Equal(1400, mtu);

        Assert.True(LinuxTun.TryReadMtuFile(WriteMtuFile("  9000  "), out mtu));
        Assert.Equal(9000, mtu);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1400 jumbo")]
    [InlineData("0")]
    [InlineData("-1")]
    public void TryReadMtuFile_GarbageOrNonPositive_IsUnsuccessful(string content)
    {
        Assert.False(LinuxTun.TryReadMtuFile(WriteMtuFile(content), out var mtu));
        Assert.Equal(0, mtu);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryReadMtuFile_MissingFile_IsUnsuccessful()
    {
        Assert.False(LinuxTun.TryReadMtuFile(Path.Combine(_dir, "nope", "mtu"), out var mtu));
        Assert.Equal(0, mtu);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryReadInterfaceMtu_UnknownInterface_IsUnsuccessful()
    {
        // no root needed: /sys/class/net/<bogus>/mtu simply does not exist → the reader loop keeps its fallback buffer
        Assert.False(LinuxTun.TryReadInterfaceMtu("idnet-does-not-exist-0", out var mtu));
        Assert.Equal(0, mtu);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(1400, 1404)]   // this project's tunnel MTU: +4 B headroom
    [InlineData(1500, 1504)]   // kernel default
    [InlineData(124, 128)]     // clamped up to the 128-byte floor
    [InlineData(1, 128)]
    [InlineData(65_531, 65_535)]
    [InlineData(65_535, 65_535)] // clamped down to the cap
    [InlineData(1_000_000, 65_535)]
    public void BufferSizeForMtu_AddsHeadroomAndClamps(int mtu, int expected)
    {
        Assert.Equal(expected, LinuxTun.BufferSizeForMtu(mtu));
    }
}
