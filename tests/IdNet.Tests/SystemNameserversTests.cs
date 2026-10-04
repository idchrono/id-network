using System.Net;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure line parsing of system upstream capture (shared by Linux and macOS — plan desktop-platform-parity made the
/// resolv.conf path serve both). Capture() itself reads a live file / registry and is not exercised here.</summary>
public class SystemNameserversTests
{
    [Fact]
    public void Nameserver_Lines_Become_Ipv4_Endpoints_On_Port_Fifty_Three()
    {
        var seen = new List<IPEndPoint>();
        SystemNameservers.ParseNameserverLine("nameserver 127.0.0.53", seen); // the stub case: systemd-resolved / mDNSResponder

        Assert.Equal([new IPEndPoint(IPAddress.Parse("127.0.0.53"), 53)], seen);
    }

    [Fact]
    public void Parsing_Is_Tolerant_Of_Whitespace_And_Case()
    {
        var seen = new List<IPEndPoint>();
        SystemNameservers.ParseNameserverLine("   NAMESERVER\t8.8.8.8  ", seen);

        Assert.Equal([new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53)], seen);
    }

    [Fact]
    public void Non_Nameserver_Lines_Are_Skipped()
    {
        var seen = new List<IPEndPoint>();
        SystemNameservers.ParseNameserverLine("# comment", seen);
        SystemNameservers.ParseNameserverLine("search home.arpa", seen);
        SystemNameservers.ParseNameserverLine("domain example.com", seen);
        SystemNameservers.ParseNameserverLine("options ndots:0", seen);

        Assert.Empty(seen);
    }

    [Fact]
    public void Non_Ipv4_And_Garbage_Hosts_Are_Skipped() // the mesh is IPv4-only — an AAAA stub would break the direct-UDP forwarder
    {
        var seen = new List<IPEndPoint>();
        SystemNameservers.ParseNameserverLine("nameserver ::1", seen);
        SystemNameservers.ParseNameserverLine("nameserver not-an-ip", seen);

        Assert.Empty(seen);
    }
}
