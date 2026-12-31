using System.Net;
using System.Text.Json;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>NetworkStore (single-network): the networks.json persistence — the default row's id / name / fixed subnet
/// and its minted UULA /48 (spec #639), and nothing else (plan per-client-keys #17: no network-wide secret). File-backed
/// cases use a temp file; the store is the single writer of it.</summary>
public class NetworkStoreTests
{
    private static string TempPath()
    {
        var path = Path.Combine(TestTempDir.Create("networks"), $"idnet-networks-{Guid.NewGuid():N}.json");
        return path;
    }

    /// <summary>The property names of every row in the file — the persisted shape.</summary>
    private static string[][] RowKeys(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return [.. doc.RootElement.GetProperty("networks").EnumerateArray().Select(r => r.EnumerateObject().Select(p => p.Name).ToArray())];
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Snapshot_Yields_The_Default_Network()
    {
        var def = new NetworkStore(null).Snapshot();
        Assert.Equal((NetworkInfo.DefaultNetworkId, "Default", NetworkStore.DefaultSubnet), (def.Id, def.Name, def.Subnet));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Persists_The_Default_Row_At_First_Boot_With_Id_Name_Subnet_And_V48_Only()
    {
        // Plan container-deploy (backups prerequisite): a fresh server must have its networks.json on disk at first boot —
        // before any web-UI mutation — or a backup captures nothing. Spec #639: the row carries the minted UULA /48 beside
        // id/name/subnet (the persisted shape the AC's restart stability reads back).
        var path = TempPath();
        try
        {
            _ = new NetworkStore(path);
            Assert.True(File.Exists(path), "networks.json must appear at first boot");
            var row = Assert.Single(RowKeys(path));
            Assert.Equal(["id", "name", "subnet", "ipv6Subnet"], row);
            Assert.DoesNotContain("pskHex", File.ReadAllText(path));

            var def = new NetworkStore(path).Snapshot(); // reload
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        }
        finally { File.Delete(path); }
    }

    // ---- spec #639: the random UULA /48 — minted once, persisted, never re-minted -------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V48_Is_Minted_At_First_Boot_As_A_UulaSlash48()
    {
        var def = new NetworkStore(null).Snapshot();
        Assert.Matches("^fd[0-9a-f]", def.Ipv6Subnet); // the fixed UULA top byte (route(8)-rendered groups may drop leading zeros, so the shape is checked by parse, not by a fixed-width regex)
        Assert.EndsWith("/48", def.Ipv6Subnet);
        var subnet = Ipv6Subnet.Parse(def.Ipv6Subnet); // a non-UULA or non-/48 entry throws — this one is a valid random /48
        Assert.Equal(def.Ipv6Subnet, subnet.Cidr);     // canonically rendered (Parse re-renders identically)
        Assert.Equal(0xFD, IPAddress.Parse(def.Ipv6Subnet.Split('/')[0]).GetAddressBytes()[0]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V48_Is_Persisted_And_Stable_Across_Restarts()
    {
        // AC 1: the /48 persists in networks.json and survives a restart — re-minting would move every device's v6
        // address across a server restart, so the persisted value wins forever (the server-key.json pattern).
        var path = TempPath();
        try
        {
            var first = new NetworkStore(path).Snapshot().Ipv6Subnet;
            var second = new NetworkStore(path).Snapshot().Ipv6Subnet; // a restart reads the file back
            Assert.Equal(first, second);
            Assert.Contains(first, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Legacy_File_GetS_A_Fresh_V48_Written_Once_And_Kept_Ever_After()
    {
        // A pre-#639 networks.json carries no ipv6Subnet: the first boot mints one and writes the current shape; every
        // later boot reads that value back and leaves the file untouched (never re-minted).
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16"}]}""");
            var minted = new NetworkStore(path).Snapshot().Ipv6Subnet;
            Assert.StartsWith("fd", minted);                                       // the UULA top byte — a fresh mint, not the legacy row's
            Assert.Equal(minted, Ipv6Subnet.Parse(minted).Cidr);                  // …and a valid /48 (Parse would throw on anything else)

            var text = File.ReadAllText(path);
            Assert.Contains(minted, text);
            var before = File.GetLastWriteTimeUtc(path);
            File.SetLastWriteTimeUtc(path, before.AddMinutes(-5));

            var reloaded = new NetworkStore(path).Snapshot().Ipv6Subnet; // a restart: the minted value reads back, unchanged
            Assert.Equal(minted, reloaded);
            Assert.Equal(before.AddMinutes(-5), File.GetLastWriteTimeUtc(path)); // and the file is NOT rewritten
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Bad_Persisted_V48_Fails_Fast_At_Boot()
    {
        // A hand-edited or corrupt /48 is an operator error: it fails loud at startup (like the v4 CIDR's mid-allocation
        // parse), never silently re-minted over.
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16","ipv6Subnet":"2001:db8::/48"}]}"""); // a global, not UULA
            Assert.Throws<ArgumentException>(() => new NetworkStore(path));
            File.WriteAllText(path, """{"networks":[{"id":"default","name":"Default","subnet":"100.64.0.0/16","ipv6Subnet":"fd6a:f42c:9107::/64"}]}"""); // a /64, not a /48
            Assert.Throws<ArgumentException>(() => new NetworkStore(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V48_Allocates_Sequentially_In_Its_Low_Order_Bits()
    {
        // The server's per-device /128 sequence: base+1 first, the offset in the subnet's low-order bits — the v6 shape
        // of OverlaySubnet.IpAt, so two networks with different /48s never collide on the same host number.
        var subnet = Ipv6Subnet.Parse("fd6a:f42c:9107::/48");
        Assert.Equal("fd6a:f42c:9107::1", subnet.IpAt(1));
        Assert.Equal("fd6a:f42c:9107::2", subnet.IpAt(2));
        Assert.Equal("fd6a:f42c:9107::1:0", subnet.IpAt(0x10000)); // the offset spills into the fourth group, still inside the /48
        var minted = Ipv6Subnet.Mint();
        Assert.StartsWith(minted.BaseAddress(), minted.IpAt(1)); // a minted /48 allocates inside itself
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Leaves_A_Current_File_Untouched()
    {
        var path = TempPath();
        try
        {
            _ = new NetworkStore(path);
            var before = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            File.SetLastWriteTimeUtc(path, before.AddMinutes(-5)); // a rewrite would move the stamp forward again

            _ = new NetworkStore(path);

            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(before.AddMinutes(-5), File.GetLastWriteTimeUtc(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Legacy_PskHex_Is_Ignored_On_Read_And_Not_Written_Back()
    {
        // A networks.json from before per-client keys (#17) still carries the retired network PSK. It is ignored on read and
        // the file is rewritten in the current shape at boot, so the old secret leaves the disk (and later backups).
        var path = TempPath();
        try
        {
            File.WriteAllText(path,
                """{"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.64.0.0/16"}]}""");
            var def = new NetworkStore(path).Snapshot();
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("pskHex", text);
            Assert.DoesNotContain("ff11", text);
            Assert.Equal(["id", "name", "subnet", "ipv6Subnet"], Assert.Single(RowKeys(path))); // spec #639: the rewritten current shape carries the minted /48 too
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Extra_Content_In_File_Does_Not_Crash_Load()
    {
        // Rows other than "default" and unknown keys are simply not used: the subnet is fixed.
        var path = TempPath();
        try
        {
            File.WriteAllText(path,
                """{"version":2,"networks":[{"id":"default","name":"Default","pskHex":"ff11","subnet":"100.65.0.0/24","extra":1},{"id":"office","name":"Office","pskHex":"aa22","subnet":"100.65.1.0/24"}]}""");
            var def = new NetworkStore(path).Snapshot();
            Assert.Equal((NetworkInfo.DefaultNetworkId, NetworkStore.DefaultSubnet), (def.Id, def.Subnet));
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Rejects_A_Corrupt_File_Without_Overwriting_It()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => new NetworkStore(path));
            Assert.Equal("{ not json", File.ReadAllText(path)); // fails loud, never silently regenerated
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Boot_Row_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var path = TempPath();
        try
        {
            _ = new NetworkStore(path); // first boot writes the default row
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, not the umask's 0644
        }
        finally { File.Delete(path); }
    }
}
