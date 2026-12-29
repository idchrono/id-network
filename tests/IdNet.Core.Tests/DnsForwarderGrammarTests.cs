using System.Net;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>The shared forwarder-entry grammar (plan dns-forwarding #135): what the settings, the API and the UI all
/// accept and reject, with the exact endpoint/port parsing plain entries carry and the ONE shared error text.</summary>
public class DnsForwarderGrammarTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("192.168.1.1", "192.168.1.1", 53)]            // the spec's AC 1 entry — port defaults to 53…
    [InlineData("192.168.1.1:5300", "192.168.1.1", 5300)]     // …and an explicit port is kept
    [InlineData(" 10.0.0.53:5353 ", "10.0.0.53", 5353)]       // the settings trim before validating; tolerated here too
    [InlineData("8.8.8.8:1", "8.8.8.8", 1)]                   // port edges are legal…
    [InlineData("8.8.8.8:65535", "8.8.8.8", 65535)]
    public void Plain_Entries_Parse_To_Their_Endpoint(string entry, string ip, int port)
    {
        Assert.True(DnsForwarderGrammar.TryParseEntry(entry, out var kind, out var plain));
        Assert.Equal(DnsEntryKind.Plain, kind);
        Assert.Equal(IPAddress.Parse(ip), plain!.Address);
        Assert.Equal(port, plain.Port);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("cloudflare")]
    [InlineData("google")]
    [InlineData("adguard")]
    [InlineData("CLOUDFLARE")] // preset names are case-insensitive, like Resolve
    [InlineData("https://dns.example/dns-query")]
    [InlineData("http://192.168.1.10:8053/dns-query")] // an explicit-scheme URL is a DoH entry even with a numeric host…
    [InlineData("http://100.64.0.1/dns-query")]        // …and plan #221 keeps the plain forms the tunnel itself serves: CGNAT/overlay
    [InlineData("http://10.0.0.5/dns-query")]          // RFC1918
    [InlineData("http://127.0.0.1:8053/dns-query")]    // loopback (a DoH shim on the box)
    [InlineData("http://localhost:8053/dns-query")]    // …by name too
    [InlineData("http://[::1]:8053/dns-query")]        // IPv6 loopback literal, bracketed as a URL host must be
    [InlineData("http://169.254.1.1/dns-query")]       // link-local
    public void DoH_Entries_Are_Doh_And_Never_Plain(string entry)
    {
        Assert.True(DnsForwarderGrammar.TryParseEntry(entry, out var kind, out var plain));
        Assert.Equal(DnsEntryKind.DoH, kind); // …the scheme wins over the colon
        Assert.Null(plain);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("system")]
    [InlineData(" System ")] // the settings trim, the grammar tolerates too — and the alias is case-insensitive like the presets
    [InlineData("SYSTEM")]
    public void The_System_Alias_Is_Its_Own_Kind_Without_An_Endpoint(string entry) // plan system-dns #167: accepted, parsed to nothing — the engine resolves it at connect
    {
        Assert.True(DnsForwarderGrammar.TryParseEntry(entry, out var kind, out var plain));
        Assert.Equal(DnsEntryKind.System, kind);
        Assert.Null(plain);
        Assert.True(DnsForwarderGrammar.IsEntry(entry));
        Assert.Null(DnsForwarderGrammar.ResolveEntry(entry)); // no DoH endpoint hides behind the alias
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResolveEntry_Maps_DoH_Entries_And_Keeps_Plain_Out()
    {
        Assert.Equal(DohProviders.CloudflareUrl, DnsForwarderGrammar.ResolveEntry("cloudflare"));
        Assert.Equal("https://dns.example/dns-query", DnsForwarderGrammar.ResolveEntry("https://dns.example/dns-query"));
        Assert.Equal("http://192.168.1.10:8053/dns-query", DnsForwarderGrammar.ResolveEntry("http://192.168.1.10:8053/dns-query")); // an admitted cleartext endpoint dials verbatim (plan #221)
        Assert.Null(DnsForwarderGrammar.ResolveEntry("http://203.0.113.53/dns-query")); // a rejected entry resolves to nothing — nothing is dialed
        Assert.Null(DnsForwarderGrammar.ResolveEntry("192.168.1.1")); // a plain entry has no DoH endpoint
        Assert.Null(DnsForwarderGrammar.ResolveEntry("dns.example.com"));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("dns.example.com")]        // a plain server is dialed by number — DNS can't be used to find DNS
    [InlineData("127.0.0.1")]              // the redirect lands ON the local resolver: a loop
    [InlineData("127.5.5.5:5300")]         // the whole 127.0.0.0/8
    [InlineData("0.0.0.0")]
    [InlineData("::1")]                    // IPv6 in any spelling…
    [InlineData("[::1]:53")]               // …bracketed included
    [InlineData("2001:4860:4860::8888")]
    [InlineData("1.2.3.4:99999")]          // port range edges…
    [InlineData("1.2.3.4:0")]              // …and zero
    [InlineData("1.2.3.4:")]               // a bare colon port
    [InlineData("1.2.3.456")]              // an octet over 255
    [InlineData("1.2.3")]                  // abbreviated IPv4 (TryParse would accept it) is not a dial-by-number address
    [InlineData("ftp://x/")]               // not a preset, not http(s), not IPv4
    [InlineData("")]
    [InlineData("   ")]
    public void Everything_Else_Is_Rejected_With_The_Entry_Quoted(string entry)
    {
        Assert.False(DnsForwarderGrammar.IsEntry(entry));
        Assert.Contains($@"'{entry.Trim()}'", DnsForwarderGrammar.Error(entry.Trim())); // the shared text quotes the (trimmed) entry verbatim
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("http://203.0.113.53/dns-query")]  // plan #221: cleartext DNS to the public internet is never the LAN case
    [InlineData("http://8.8.8.8/dns-query")]       // …a public resolver's literal is the same egress
    [InlineData("http://clear.example/dns-query")] // and over http a hostname resolves to nothing trustworthy — no resolution, no trust
    public void PlainHttp_To_Public_Destinations_Is_Rejected(string entry)
    {
        Assert.False(DnsForwarderGrammar.IsEntry(entry));
        Assert.Contains($@"'{entry}'", DnsForwarderGrammar.Error(entry)); // the shared text still quotes the rejected entry verbatim
        Assert.True(DnsForwarderGrammar.IsNonPrivateHttpEntry(entry));    // the load filter's warn-and-drop class (plan #221)
        Assert.Null(DnsForwarderGrammar.ResolveEntry(entry));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("ftp://x/")]                              // not an http URL — ordinary garbage, never the warned class
    [InlineData("dns.example.com")]                       // …same for a bare hostname
    [InlineData("203.0.113.53")]                          // …same for a public plain entry (unchanged #135 territory)
    [InlineData("https://203.0.113.53/dns-query")]        // https goes anywhere — no cleartext to warn about
    [InlineData("http://192.168.1.10:8053/dns-query")]    // an admitted private http entry is valid, not a rejection class
    [InlineData("http://localhost:8053/dns-query")]       // …same by name
    [InlineData("cloudflare")]
    [InlineData("")]
    [InlineData(null)]
    public void NonPrivateHttpEntry_selects_only_the_newly_rejected_class(string? entry) =>
        Assert.False(DnsForwarderGrammar.IsNonPrivateHttpEntry(entry));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Shared_Error_Text_Names_Every_Entry_Form()
    {
        // The full string is the contract the UI mirror reproduces VERBATIM (utils.ts + its vitest pin change with it).
        var msg = DnsForwarderGrammar.Error("dns.example.com");
        Assert.Equal(@"unknown DNS forwarder 'dns.example.com' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)", msg);
        Assert.Contains("cloudflare, google, adguard", msg); // preset
        Assert.Contains("system", msg);                      // the alias (plan system-dns #167)
        Assert.Contains("https URL (http only for a LAN/private address)", msg); // URL — plan #221 names the cleartext rule right in the hint
        Assert.Contains("IPv4 address", msg);                // plain
        Assert.DoesNotContain("unknown DoH provider", msg);  // the retired wording is gone from the shared text
    }
}
