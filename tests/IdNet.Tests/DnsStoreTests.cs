using IdNet.Server.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>DnsStore (plan server-controlled-dns): dns.json persistence with the NetworkStore conventions —
/// defaults on a fresh install, save/reload round-trip, loud failure on a corrupt file, and clamped (never
/// fatal) values from a hand-edited file: the operator fixes it in the web UI, the mesh keeps working.</summary>
public class DnsStoreTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"idnet-dns-{Guid.NewGuid():N}.json");

    [Fact]
    public void No_File_Means_Defaults()
    {
        var store = new DnsStore(null);
        Assert.Equal(DnsSettings.Defaults, store.Current);
        var d = DnsSettings.Defaults;
        Assert.True(d.Enabled);
        Assert.Equal(5353, d.Port);
        Assert.True(d.UseDoh);
        Assert.Equal("https://cloudflare-dns.com/dns-query", d.DohUrl);
        Assert.Null(d.PlainUpstream);
    }

    [Fact]
    public void Save_RoundTrips_Through_The_File()
    {
        var path = TempPath();
        try
        {
            var s = new DnsSettings(true, 5353, false, "https://dns.google/dns-query", "198.51.100.53:5353");
            var first = new DnsStore(path);
            first.Save(s);
            Assert.True(File.Exists(path));
            Assert.Equal(s, new DnsStore(path).Current); // a reload sees exactly what was saved
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Corrupt_File_Fails_Loud_At_Startup()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => new DnsStore(path));

            File.WriteAllText(path, "");
            Assert.ThrowsAny<Exception>(() => new DnsStore(path)); // empty file
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Out_Of_Range_File_Values_Are_Clamped_Not_Fatal()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"enabled":true,"port":0,"useDoh":true,"dohUrl":"","plainUpstream":"  "}""");
            var s = new DnsStore(path).Current;
            Assert.Equal(5353, s.Port); // port 0 is not bindable by choice — clamp to the default
            Assert.Equal("https://cloudflare-dns.com/dns-query", s.DohUrl); // blank URL clamps to the default
            Assert.Null(s.PlainUpstream); // blank upstream normalizes to null
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Save_Without_A_Path_Keeps_Values_In_Memory()
    {
        var store = new DnsStore(null);
        store.Save(new DnsSettings(false, 53, false, "https://cloudflare-dns.com/dns-query", null));
        var s = store.Current;
        Assert.False(s.Enabled);
        Assert.Equal(53, s.Port);
        Assert.False(s.UseDoh);
    }
}
