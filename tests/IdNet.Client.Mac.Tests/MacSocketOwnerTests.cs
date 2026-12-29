using System.Buffers.Binary;
using System.Net;
using IdNet.Client.Mac;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>macOS per-flow app identity (plan macos-app-groups steps 2–3) off-macOS: the <c>pcblist_n</c> parser, the owner match,
/// the snapshot reuse window, and pid → app id.
/// <para/>
/// The parse and owner-match tests drive REAL recorded bytes: <c>Fixtures/mac-pcblist-{tcp,udp}.bin</c> are
/// <c>net.inet.{tcp,udp}.pcblist_n</c> dumps read with <c>sysctlbyname</c>, unprivileged, on a macOS 26.6.2 host and sanitized
/// in place — the kernel's record lengths, kinds, alignment and counts, ports and protocol/family bytes are kept exactly as
/// emitted, every IPv4 field and both pids are remapped to synthetic values that keep their class and equality (issue #45
/// task 01). They are what prove the xnu offsets <c>MacSocketOwner</c> cites.
/// <see cref="PcbBlob"/> builds synthetic blobs only for what no real dump can contain — malformed, truncated, unknown-kind
/// or empty lists — and for the delegated (<c>so_e_pid != so_last_pid</c>) case: macOS 26.6.2 will not record one for an
/// unprivileged setter (<c>SO_DELEGATED</c> to another pid answers EACCES, and nsurlsessiond leaves <c>so_e_pid</c> 0 for its
/// own transfers, both verified on the host — issue #45), so that branch stays synthetic until a root-captured dump lands.</summary>
public sealed class MacSocketOwnerTests
{
    private const byte Tcp = 6;
    private const byte Udp = 17;
    private static readonly uint Overlay = Ip("100.64.0.7");
    private static readonly uint Remote = Ip("93.184.216.34");

    // ---- the recorded fixtures -----------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Recorded_Tcp_Dump_Parses_As_The_Kernel_Wrote_It()
    {
        var entries = MacSocketOwner.ParsePcbList(Fixture("mac-pcblist-tcp.bin"));

        // shape facts of a real host's TCP table — loose thresholds, not exact volatile counts:
        Assert.True(entries.Count >= 25, $"{entries.Count} entries in a 45 KB recorded dump");
        Assert.Contains(entries, e => e.ForeignIp == 0 && e.ForeignPort == 0); // listeners present
        Assert.Contains(entries, e => e.ForeignIp != 0); // connected sockets present
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Recorded_Udp_Dump_Parses_As_The_Kernel_Wrote_It()
    {
        var entries = MacSocketOwner.ParsePcbList(Fixture("mac-pcblist-udp.bin"));

        Assert.True(entries.Count >= 20, $"{entries.Count} entries in a 24 KB recorded dump");
        Assert.Contains(entries, e => e.LocalIp == 0); // wildcard binds, the UDP norm on a real host
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Recorded_Tcp_Dump_Answers_OwnerPid_For_A_Flow_Built_From_Its_Own_Entry()
    {
        var entries = MacSocketOwner.ParsePcbList(Fixture("mac-pcblist-tcp.bin"));
        // a connected socket whose local port appears once, so the match below is unambiguous (the frozen fixture
        // makes this a deterministic pick). OwnerPid — not LastPid — is the expectation so this test keeps its meaning,
        // and starts proving the effective-pid rule on real bytes, when the root-captured re-record (issue #45 manual
        // step) puts a delegated entry into the fixture:
        var entry = entries
            .Where(e => e.ForeignIp != 0 && e.LastPid > 0 && entries.Count(o => o.LocalPort == e.LocalPort) == 1)
            .First();

        var owner = Owner(tcp: Fixture("mac-pcblist-tcp.bin"));
        Assert.Equal(entry.OwnerPid, owner.OwnerPid(new FlowKey(Tcp, entry.LocalIp, entry.LocalPort, entry.ForeignIp, entry.ForeignPort)));

        var freePort = Enumerable.Range(1, 65534).First(p => entries.All(e => e.LocalPort != p));
        Assert.Null(owner.OwnerPid(new FlowKey(Tcp, entry.LocalIp, freePort, entry.ForeignIp, entry.ForeignPort))); // no such socket
        Assert.Null(owner.OwnerPid(new FlowKey(Tcp, entry.LocalIp ^ 0x0000FF00u, entry.LocalPort, entry.ForeignIp, entry.ForeignPort))); // another source
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Recorded_Udp_Dump_Attributes_A_Source_Port_On_A_Wildcard_Bind()
    {
        var entries = MacSocketOwner.ParsePcbList(Fixture("mac-pcblist-udp.bin"));
        var entry = entries
            .Where(e => e.LocalIp == 0 && e.LocalPort > 0 && e.LastPid > 0 &&
                        entries.Count(o => o.LocalPort == e.LocalPort) == 1)
            .First();

        var owner = Owner(udp: Fixture("mac-pcblist-udp.bin"));
        Assert.Equal(entry.OwnerPid, owner.OwnerPid(new FlowKey(Udp, Overlay, entry.LocalPort, Remote, 53))); // UDP matches INADDR_ANY binds
    }

    // ---- the parser ----------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Leaves_Out_Ipv6_Only_Sockets_And_Skips_Unknown_Kinds()
    {
        var blob = new PcbBlob()
            .Socket(Overlay, 1000, Remote, 53, lastPid: 10, ePid: 0, ipv6Only: true)
            .Unknown(kind: 0x400, length: 44)
            .Socket(Overlay, 2000, Remote, 53, lastPid: 20, ePid: 0)
            .Build();

        var entry = Assert.Single(MacSocketOwner.ParsePcbList(blob));

        Assert.Equal(2000, entry.LocalPort);
        Assert.Equal(20, entry.LastPid);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Empty_List_Is_The_Header_Alone() =>
        Assert.Empty(MacSocketOwner.ParsePcbList(new PcbBlob().Build(trailer: false)));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Truncated_Or_Malformed_Blob_Throws_The_Specific_Exception()
    {
        var blob = new PcbBlob().Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true).Build();

        Assert.Throws<PcbListFormatException>(() => MacSocketOwner.ParsePcbList(blob.AsSpan(0, 10)));     // shorter than xinpgen
        Assert.Throws<PcbListFormatException>(() => MacSocketOwner.ParsePcbList(blob.AsSpan(0, 24 + 60))); // mid-xinpcb_n
        Assert.Throws<PcbListFormatException>(() => MacSocketOwner.ParsePcbList(blob.AsSpan(0, blob.Length - 24))); // no trailer

        var badLength = blob.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badLength.AsSpan(24), 12); // the xinpcb_n claims 12 bytes
        Assert.Throws<PcbListFormatException>(() => MacSocketOwner.ParsePcbList(badLength));

        var shortInpcb = new PcbBlob().Unknown(kind: 0x010, length: 40).Build(); // an XSO_INPCB too short for the address
        Assert.Throws<PcbListFormatException>(() => MacSocketOwner.ParsePcbList(shortInpcb));
    }

    // ---- the owner match -----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Tcp_Socket_Connected_Elsewhere_On_A_Reused_Port_Does_Not_Answer()
    {
        var owner = Owner(tcp: new PcbBlob()
            .Socket(Overlay, 50_123, Ip("1.1.1.1"), 443, lastPid: 55, ePid: 0, tcp: true) // TIME_WAIT predecessor
            .Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true)
            .Build());

        Assert.Equal(812, owner.OwnerPid(new FlowKey(Tcp, Overlay, 50_123, Remote, 443)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Prefers_An_Exact_Bind_Over_Inaddr_Any_But_Tcp_Ignores_It()
    {
        // (wildcard matching itself is proven on real bytes by The_Recorded_Udp_Dump_Attributes_A_Source_Port_On_A_Wildcard_Bind;
        // no recorded dump can guarantee this port owned by BOTH an ANY and an exact bind, so the preference rule stays synthetic)
        var both = Owner(udp: new PcbBlob()
            .Socket(0, 6000, 0, 0, lastPid: 300, ePid: 0)
            .Socket(Overlay, 6000, 0, 0, lastPid: 400, ePid: 0)
            .Build());
        Assert.Equal(400, both.OwnerPid(new FlowKey(Udp, Overlay, 6000, Remote, 53)));

        var tcpAny = Owner(tcp: new PcbBlob().Socket(0, 7000, 0, 0, lastPid: 500, ePid: 0, tcp: true).Build());
        Assert.Null(tcpAny.OwnerPid(new FlowKey(Tcp, Overlay, 7000, Remote, 443))); // INADDR_ANY is a UDP-only match
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Delegated_Socket_Is_Attributed_To_Its_Effective_Pid()
    {
        var owner = Owner(tcp: new PcbBlob()
            .Socket(Overlay, 40_000, Remote, 443, lastPid: 150, ePid: 2048, tcp: true) // nsurlsessiond on behalf of 2048
            .Socket(Overlay, 40_001, Remote, 443, lastPid: 150, ePid: 150, tcp: true)  // e_pid = last pid: no delegation
            .Socket(Overlay, 40_002, Remote, 443, lastPid: 0, ePid: 0, tcp: true)      // kernel-owned
            .Build());

        Assert.Equal(2048, owner.OwnerPid(new FlowKey(Tcp, Overlay, 40_000, Remote, 443)));
        Assert.Equal(150, owner.OwnerPid(new FlowKey(Tcp, Overlay, 40_001, Remote, 443)));
        Assert.Null(owner.OwnerPid(new FlowKey(Tcp, Overlay, 40_002, Remote, 443)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Other_Protocols_Read_Nothing()
    {
        var reads = 0;
        var owner = new MacSocketOwner(readSysctl: _ => { reads++; return new PcbBlob().Build(); });

        Assert.Null(owner.OwnerPid(new FlowKey(1, Overlay, 0, Remote, 0))); // ICMP
        Assert.Equal(0, reads);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Snapshot_Is_Reused_For_50_Ms_And_A_Miss_In_A_Reused_One_Reads_Again()
    {
        long now = 1_000;
        var reads = new List<string>();
        var tcp = new PcbBlob()
            .Socket(Overlay, 1, Remote, 443, lastPid: 11, ePid: 0, tcp: true)
            .Socket(Overlay, 2, Remote, 443, lastPid: 22, ePid: 0, tcp: true)
            .Build();
        var udp = new PcbBlob().Socket(Overlay, 3, 0, 0, lastPid: 33, ePid: 0).Build();
        var owner = new MacSocketOwner(
            readSysctl: name => { reads.Add(name); return name == MacSocketOwner.TcpPcbListSysctl ? tcp : udp; },
            nowMs: () => now);

        Assert.Equal(11, owner.OwnerPid(new FlowKey(Tcp, Overlay, 1, Remote, 443)));
        now += MacSocketOwner.SnapshotReuseMs; // still inside the window
        Assert.Equal(22, owner.OwnerPid(new FlowKey(Tcp, Overlay, 2, Remote, 443)));
        Assert.Equal([MacSocketOwner.TcpPcbListSysctl], reads);

        Assert.Equal(33, owner.OwnerPid(new FlowKey(Udp, Overlay, 3, Remote, 53))); // each protocol has its own snapshot
        Assert.Equal(2, reads.Count);

        Assert.Null(owner.OwnerPid(new FlowKey(Tcp, Overlay, 9, Remote, 443))); // a miss in a REUSED snapshot: one fresh read
        Assert.Equal(3, reads.Count);

        now += MacSocketOwner.SnapshotReuseMs + 1; // past the window: the next lookup reads anew …
        Assert.Null(owner.OwnerPid(new FlowKey(Tcp, Overlay, 9, Remote, 443))); // … and a miss in that FRESH read is final
        Assert.Equal(4, reads.Count);
        Assert.Equal(11, owner.OwnerPid(new FlowKey(Tcp, Overlay, 1, Remote, 443))); // reused again
        Assert.Equal(4, reads.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Malformed_List_Surfaces_To_The_Caller()
    {
        var owner = new MacSocketOwner(readSysctl: _ => new byte[7]);

        Assert.Throws<PcbListFormatException>(() => owner.OwnerPid(new FlowKey(Tcp, Overlay, 1, Remote, 443)));
    }

    // ---- pid → app ------------------------------------------------------------------------------------------

    private const string ChromeHelper =
        "/Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Versions/130.0.6723.70/Helpers/" +
        "Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Helper_Nested_In_An_App_Counts_As_The_Outer_Bundle()
    {
        var asked = new List<string>();

        var id = MacSocketOwner.AppIdForExecutable(ChromeHelper, dir => { asked.Add(dir); return dir.EndsWith("Google Chrome.app") ? "com.google.Chrome" : "com.google.Chrome.helper"; });

        Assert.Equal("com.google.Chrome", id);
        Assert.Equal(["/Applications/Google Chrome.app"], asked);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Executable_Outside_A_Bundle_Is_Its_Path()
    {
        Assert.Equal("/usr/bin/curl", MacSocketOwner.AppIdForExecutable("/usr/bin/curl", _ => "never.asked"));
        Assert.Equal("/opt/tools/run.app", MacSocketOwner.AppIdForExecutable("/opt/tools/run.app", _ => "never.asked")); // a FILE named .app
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Bundle_Without_An_Id_Falls_Back_To_The_Path()
    {
        const string exe = "/Applications/Odd.app/Contents/MacOS/odd";

        Assert.Equal(exe, MacSocketOwner.AppIdForExecutable(exe, _ => null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AppsOf_Maps_A_Pid_And_Caches_Bundle_Ids_Per_Bundle()
    {
        var plistReads = 0;
        var paths = new Dictionary<int, string?>
        {
            [1] = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            [2] = ChromeHelper,
            [3] = "/usr/bin/curl",
            [4] = null, // exited
        };
        var owner = new MacSocketOwner(
            executableOf: pid => pid == 5 ? throw new IOException("gone") : paths[pid],
            bundleIdOf: _ => { plistReads++; return "com.google.Chrome"; });

        Assert.Equal(["com.google.Chrome"], owner.AppsOf(1));
        Assert.Equal(["com.google.Chrome"], owner.AppsOf(2));
        Assert.Equal(["/usr/bin/curl"], owner.AppsOf(3));
        Assert.Empty(owner.AppsOf(4));
        Assert.Empty(owner.AppsOf(5));
        Assert.Equal(1, plistReads); // both Chrome pids share one bundle-id read
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Off_MacOS_The_Default_Readers_Refuse_Rather_Than_Guess()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // the real sysctl answers there
        }

        var owner = new MacSocketOwner();

        Assert.Throws<PlatformNotSupportedException>(() => owner.OwnerPid(new FlowKey(Tcp, Overlay, 1, Remote, 443)));
        Assert.Empty(owner.AppsOf(1));
    }

    // ---- fixtures -------------------------------------------------------------------------------------------

    private static uint Ip(string dotted) => Ipv4Cidr.ToUInt32(IPAddress.Parse(dotted));

    /// <summary>A recorded <c>pcblist_n</c> dump under <c>tests/IdNet.Client.Mac.Tests/Fixtures</c>, resolved by walking up from
    /// the build output to the <c>IdNet.slnx</c> anchor (the <c>ApiContractGoldenTests</c> goldens pattern) so it loads
    /// from any layout on any OS — the parser and this file I/O are pure BCL, there is no OS gate on this path.</summary>
    private static byte[] Fixture(string name)
    {
        var dir = AppContext.BaseDirectory; // walk up to the repo root (the IdNet.slnx anchor) so the fixtures resolve from any build output layout
        while (dir is not null && !File.Exists(Path.Combine(dir, "IdNet.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        var file = Path.Combine(dir!, "tests", "IdNet.Client.Mac.Tests", "Fixtures", name);
        Assert.True(File.Exists(file), $"recorded pcblist fixture {file} missing");
        return File.ReadAllBytes(file);
    }

    private static MacSocketOwner Owner(byte[]? tcp = null, byte[]? udp = null) =>
        new(readSysctl: name => (name == MacSocketOwner.TcpPcbListSysctl ? tcp : udp) ?? new PcbBlob().Build(trailer: false),
            nowMs: () => 0);

    /// <summary>Builds a <c>pcblist_n</c> blob from the xnu layout (see <c>MacSocketOwner.cs</c>): a 24-byte <c>xinpgen</c>, per socket
    /// an <c>xinpcb_n</c> (104 B), <c>xsocket_n</c> (104 B), two <c>xsockbuf_n</c> (32 B), an <c>xsockstat_n</c> and — for TCP — an
    /// <c>xtcpcb_n</c>, each 8-byte aligned and length-prefixed, then the trailing <c>xinpgen</c>. Little-endian integers, network-order
    /// ports and addresses. The stats / tcpcb lengths are arbitrary (the parser skips them by length).</summary>
    internal sealed class PcbBlob
    {
        private readonly List<byte[]> _records = [];
        private int _count;

        public PcbBlob Socket(uint localIp, int localPort, uint foreignIp, int foreignPort, int lastPid, int ePid,
            bool tcp = false, bool ipv6Only = false)
        {
            var inp = Record(MacSocketOwner.XsoInpcb, 104);
            BinaryPrimitives.WriteUInt16BigEndian(inp.AsSpan(MacSocketOwner.InpFportOffset), (ushort)foreignPort);
            BinaryPrimitives.WriteUInt16BigEndian(inp.AsSpan(MacSocketOwner.InpLportOffset), (ushort)localPort);
            inp[MacSocketOwner.InpVflagOffset] = ipv6Only ? (byte)0x2 : (byte)0x1;
            inp[46] = tcp ? Tcp : Udp; // inp_ip_p
            BinaryPrimitives.WriteUInt32BigEndian(inp.AsSpan(MacSocketOwner.InpFaddr4Offset), foreignIp);
            BinaryPrimitives.WriteUInt32BigEndian(inp.AsSpan(MacSocketOwner.InpLaddr4Offset), localIp);

            var so = Record(MacSocketOwner.XsoSocket, 104);
            BinaryPrimitives.WriteInt32LittleEndian(so.AsSpan(36), tcp ? Tcp : Udp); // xso_protocol
            BinaryPrimitives.WriteInt32LittleEndian(so.AsSpan(40), 2);                // xso_family = AF_INET
            BinaryPrimitives.WriteInt32LittleEndian(so.AsSpan(64), 501);              // so_uid
            BinaryPrimitives.WriteInt32LittleEndian(so.AsSpan(MacSocketOwner.SoLastPidOffset), lastPid);
            BinaryPrimitives.WriteInt32LittleEndian(so.AsSpan(MacSocketOwner.SoEPidOffset), ePid);

            _records.Add(inp);
            _records.Add(so);
            _records.Add(Record(0x002, 32));  // XSO_RCVBUF
            _records.Add(Record(0x004, 32));  // XSO_SNDBUF
            _records.Add(Record(0x008, 264)); // XSO_STATS
            if (tcp)
            {
                _records.Add(Record(0x020, 204)); // XSO_TCPCB — not a multiple of 8: padded to 208 by ROUNDUP64
            }

            _count++;
            return this;
        }

        public PcbBlob Unknown(uint kind, int length)
        {
            _records.Add(Record(kind, length));
            return this;
        }

        public byte[] Build(bool trailer = true)
        {
            var blob = new List<byte>(Xinpgen(_count));
            foreach (var record in _records)
            {
                blob.AddRange(record);
                blob.AddRange(new byte[(8 - record.Length % 8) % 8]); // ROUNDUP64
            }

            if (trailer)
            {
                blob.AddRange(Xinpgen(_count));
            }

            return [.. blob];
        }

        private static byte[] Record(uint kind, int length)
        {
            var record = new byte[length];
            BinaryPrimitives.WriteUInt32LittleEndian(record, (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), kind);
            return record;
        }

        private static byte[] Xinpgen(int count)
        {
            var header = new byte[MacSocketOwner.XinpgenLen];
            BinaryPrimitives.WriteUInt32LittleEndian(header, MacSocketOwner.XinpgenLen);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)count);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), 4242);  // xig_gen
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), 4343); // xig_sogen
            return header;
        }
    }
}
