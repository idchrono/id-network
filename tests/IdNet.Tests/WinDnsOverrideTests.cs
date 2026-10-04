using System.Net;
using System.Runtime.InteropServices;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the Windows adapter-DNS override (state file round-trip, stale-marker detection, and the exact
/// IP_ADDR_STRING bytes handed to SetCurrentAddressEntries) — asserted off-Windows like WinNetConfigTests asserts its rows.
/// The registry read + iphlpapi write need a real machine and are not exercised here.</summary>
public class WinDnsOverrideTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "idnet-windnstests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact]
    public void The_Override_Targets_Loopback_Port_Fifty_Three_Because_An_Interface_Dns_List_Has_No_Ports() =>
        Assert.Equal(53, WinDnsOverride.OverridePort); // apps always ask <server>:53 — there is no other option on this platform

    [Fact]
    public void State_Round_Trips_A_Static_Snapshot()
    {
        var path = Path.Combine(_dir, "static.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, WinDnsOverride.SerializeState(new WinDnsOverride.State(12, ["8.8.8.8", "9.9.9.9"])));

        var loaded = WinDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        Assert.Equal(12u, loaded!.InterfaceIndex);
        Assert.Equal(["8.8.8.8", "9.9.9.9"], loaded.PreviousServers); // order preserved — the resolver's forward order depends on it
    }

    [Fact]
    public void State_Round_Trips_A_Dhcp_Assigned_Snapshot_As_Null()
    {
        var path = Path.Combine(_dir, "dhcp.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, WinDnsOverride.SerializeState(new WinDnsOverride.State(7, null)));

        var loaded = WinDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        Assert.Equal(7u, loaded!.InterfaceIndex);
        Assert.Null(loaded.PreviousServers); // absence IS the "DHCP-assigned" marker — restore must hand DNS back to DHCP, not an empty static list
    }

    [Fact]
    public void LoadState_Returns_Null_When_Missing_Corrupt_Or_Zero_Indexed()
    {
        Directory.CreateDirectory(_dir);
        Assert.Null(WinDnsOverride.LoadState(Path.Combine(_dir, "absent.json"))); // no file → nothing to restore

        var corrupt = Path.Combine(_dir, "corrupt.json");
        File.WriteAllText(corrupt, "{ not json ");
        Assert.Null(WinDnsOverride.LoadState(corrupt)); // a torn write must read as "no record", never throw into the teardown path

        var zeroed = Path.Combine(_dir, "zeroed.json");
        File.WriteAllText(zeroed, WinDnsOverride.SerializeState(new WinDnsOverride.State(0, ["8.8.8.8"])));
        Assert.Null(WinDnsOverride.LoadState(zeroed)); // interface 0 is not a real adapter — restoring into it would be worse than DHCP fallback
    }

    [Fact]
    public void IsOurMarker_Recognizes_Exactly_Own_Stale_List()
    {
        Assert.True(WinDnsOverride.IsOurMarker(["127.0.0.1"])); // the override survived a crash + reboot with no state file left — snapshotting it would restore DNS to our dead port forever

        Assert.False(WinDnsOverride.IsOurMarker(null));          // nothing configured (DHCP)
        Assert.False(WinDnsOverride.IsOurMarker([]));            // empty static list
        Assert.False(WinDnsOverride.IsOurMarker(["8.8.8.8"]));   // a real server: the normal case to restore
        Assert.False(WinDnsOverride.IsOurMarker(["127.0.0.1", "8.8.8.8"])); // our marker PLUS something else is not OUR stale state — don't clobber it
    }

    [Fact]
    public void AddrStringList_Lays_Out_One_Forty_Byte_Entry_Per_Server()
    {
        var list = WinDnsOverride.BuildAddrStringList(["127.0.0.1"]); // the actual override value: loopback, port 53 implied by the platform
        try
        {
            Assert.Equal(0, Marshal.ReadInt32(list));                 // Next of a single entry is 0 (last) — and the whole allocation is exactly one IP_ADDR_STRING

            var addr = new byte[16];
            Marshal.Copy(list + 4, addr, 0, 16);
            Assert.Equal("127.0.0.1", System.Text.Encoding.ASCII.GetString(addr).TrimEnd('\0')); // ASCII, NUL-padded to MaxIpAddressString(16)

            var tail = new byte[20];                                  // Mask + Context: deterministic zeros (AllocHGlobal does not zero-fill)
            Marshal.Copy(list + 20, tail, 0, 20);
            Assert.All(tail, b => Assert.Equal(0, b));
        }
        finally { WinDnsOverride.FreeAddrStringList(list); }
    }

    [Fact]
    public void AddrStringList_Chains_Entries_By_Relative_Offset()
    {
        var list = WinDnsOverride.BuildAddrStringList(["1.2.3.4", "5.6.7.8"]);
        try
        {
            Assert.Equal(40, Marshal.ReadInt32(list));                // entry 0 → next is +40 (one full IP_ADDR_STRING)
            Assert.Equal(0, Marshal.ReadInt32(list + 40));            // entry 1 is last

            var first = new byte[16]; Marshal.Copy(list + 4, first, 0, 16);
            var second = new byte[16]; Marshal.Copy(list + 44, second, 0, 16);
            Assert.Equal("1.2.3.4", System.Text.Encoding.ASCII.GetString(first).TrimEnd('\0')); // file order preserved — the resolver's forward order depends on it
            Assert.Equal("5.6.7.8", System.Text.Encoding.ASCII.GetString(second).TrimEnd('\0'));

            var mask = new byte[16]; Marshal.Copy(list + 20, mask, 0, 16); // every entry carries zeroed Mask bytes
            Assert.All(mask, b => Assert.Equal(0, b));
        }
        finally { WinDnsOverride.FreeAddrStringList(list); }
    }
}
