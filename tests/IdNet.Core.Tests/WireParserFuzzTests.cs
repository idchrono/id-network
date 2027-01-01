using System.Buffers.Binary;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #643: the seeded fuzz + property suite over the wire-facing parsers — the UDP envelope
/// (<see cref="Wire"/>), the control framing (<see cref="ControlFraming"/>), the data-link framing
/// (<see cref="DataLinkFraming"/>), the IPv4 packet parsing (<see cref="IpV4"/>/<see cref="UdpOverIpv4"/>), the
/// DNS query/response parsing (<see cref="DnsWire"/>) and the handshake unframing (<see cref="IdNet.Core.Crypto.Handshake"/>).
/// The mutation sweeps ride <see cref="FuzzHarness"/> over the committed seed corpus (<see cref="FuzzWireTargets"/>):
/// one test per target, each asserting the parser throws only its documented contract types and never hangs. The
/// property theories pin the round trip (encode → parse byte-identical) and parser totality over random valid and
/// crafted junk samples; the DNS label-bounds test pins that a crafted name never explodes allocation or the
/// deadline. The self-tests pin the guard itself (the #621 planted-violation idiom — both the exception and the
/// hang shapes), the shrink step (a crash minimizes to a small reproducible byte string) and the vacuous-run
/// refusals (an empty corpus and a checks-less target are both setup errors). No new dependency — the seeded engine covers the input space
/// libFuzzer would, and the failures stay ordinary xUnit tests.</summary>
public class WireParserFuzzTests
{
    // ---- the mutation sweeps: one test per target ----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wire_Mutation_Sweep_Throws_Nothing_Outside_Its_Contract()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.WireTarget, FuzzWireTargets.WireSeeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ControlFraming_Mutation_Sweep_Only_Ever_Throws_InvalidDataException()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.ControlTarget, FuzzWireTargets.ControlSeeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DataLinkFraming_Mutation_Sweep_Only_Ever_Throws_Its_Documented_Frames()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.DataLinkTarget, FuzzWireTargets.DataLinkSeeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ipv4_Mutation_Sweep_Never_Throws_And_TryFlow_Never_Allocates()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.Ipv4Target, FuzzWireTargets.Ipv4Seeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dns_Mutation_Sweep_Never_Throws()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.DnsTarget, FuzzWireTargets.DnsSeeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handshake_Mutation_Sweep_Only_Ever_Throws_CryptographicFailure()
    {
        var result = FuzzHarness.Sweep(FuzzWireTargets.HandshakeTarget, FuzzWireTargets.HandshakeSeeds, FuzzHarness.CasesPerTarget);
        Assert.True(result.Passed, result.Report());
    }

    // ---- the round-trip properties: encode → parse byte-identical ------------------------------------------------

    private static readonly UdpType[] DefinedTypes = [UdpType.HsInit, UdpType.HsReply, UdpType.Data, UdpType.WhoAmI, UdpType.WhoAmIResp];

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x49444E31)] // "IDN1" — the envelope magic itself as the seed
    [InlineData(0x57495245)] // "WIRE"
    [InlineData(0x46555A5A)] // "FUZZ" — int-safe literals only (xUnit's InlineData boxes them as their literal type)
    public void Envelope_Round_Trip_Is_Byte_Identical_Over_Random_Valid_Samples(int seed)
    {
        var rng = new Random(seed);
        for (int i = 0; i < 24; i++)
        {
            var type = DefinedTypes[rng.Next(DefinedTypes.Length)];
            var src = RandomBytes(rng, 16);
            var dst = RandomBytes(rng, 16);
            var body = RandomBytes(rng, rng.Next(0, 201));

            var datagram = Wire.Encode(type, src, dst, body);
            Assert.True(Wire.TryParse(datagram, out var parsed), $"seed {seed:X8}, sample {i}: a valid envelope failed to parse");
            Assert.Equal(type, parsed.Type);
            Assert.Equal(src, parsed.SrcId);
            Assert.Equal(dst, parsed.DstId);
            Assert.Equal(body, parsed.Body.ToArray());
            Assert.Equal(datagram, Wire.Encode(parsed.Type, parsed.SrcId, parsed.DstId, parsed.Body.ToArray())); // re-encode byte-identical
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x4354524C)] // "CTRL"
    [InlineData(0x46524D45)] // "FRME"
    [InlineData(0x53574550)] // "SWEP" — int-safe literals only (xUnit's InlineData boxes them as their literal type)
    public async Task ControlFrame_Round_Trip_Is_Byte_Identical_Over_Random_Valid_Samples(int seed)
    {
        var rng = new Random(seed);
        for (int i = 0; i < 12; i++)
        {
            var msg = RandomControlMessage(rng);
            var frame = ControlFraming.Frame(msg);

            var parsed = await ControlFraming.ReadAsync(new MemoryStream(frame), CancellationToken.None);
            Assert.NotNull(parsed);
            Assert.IsNotType<ControlUnknown>(parsed!); // a known type must decode, never skip
            Assert.Equal(msg.GetType(), parsed!.GetType());
            Assert.Equal(frame, ControlFraming.Frame(parsed!)); // re-frame byte-identical
        }
    }

    // ---- parser totality: no throw outside the contract on any input ----------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)] // empty
    [InlineData(1)] // 64 zero bytes
    [InlineData(2)] // 64 0xFF bytes
    [InlineData(3)] // the envelope magic followed by garbage
    [InlineData(4)] // 64 seeded random bytes
    [InlineData(5)] // a golden seed truncated in half
    public void Parser_Totality_Holds_Over_Crafted_Junk_Shape(int shape)
    {
        var input = JunkShape(shape);
        Assert.False(FuzzHarness.Reproduce(FuzzWireTargets.TotalityTarget, input),
            $"junk shape {shape} ({Convert.ToHexString(input)}) threw outside the contract");
    }

    private static byte[] JunkShape(int shape)
    {
        switch (shape)
        {
            case 0:
                return [];
            case 1:
                return new byte[64];
            case 2:
                return Enumerable.Repeat((byte)0xFF, 64).ToArray();
            case 3:
                var magic = new byte[64];
                BinaryPrimitives.WriteUInt32BigEndian(magic, Wire.Magic);
                magic.AsSpan(4).Fill(0x42);
                return magic;
            case 4:
                return RandomBytes(new Random(0xC0FFEE), 64);
            default:
                var seed = FuzzWireTargets.DnsSeeds[0].Sample;
                return seed[..(seed.Length / 2)];
        }
    }

    // ---- the DNS label bounds: a crafted name never explodes allocation or the deadline ------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Crafted_Dns_Names_Never_Explode_Allocation_Or_The_Deadline()
    {
        var budget = TimingBudget.Beat(100); // the parse deadline: 100 poll beats + the load floor (#617 policy)
        foreach (var crafted in CraftedDnsNames())
        {
            // The parse rides its own task so Wait can bound it: a crafted name that outstays the budget is
            // a hang (TimeoutException) — the outcome-wait shape the #617 helper exists for. The allocation
            // bound is measured on the task's own thread (the per-thread allocation counter).
            var work = Task.Run(() =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var queryOk = DnsWire.TryParseQuery(crafted, out _, out var qname, out _, out _);
                var responseOk = DnsWire.TryParseResponse(crafted, out _, out _, out var rname, out var answers);
                return (queryOk, qname, responseOk, rname, answers, allocated: GC.GetAllocatedBytesForCurrentThread() - before);
            });

            try
            {
                Wait.UntilAsync(() => work.IsCompleted, budget).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                Assert.Fail($"a {crafted.Length}-byte crafted DNS input outstayed the {budget.Ceiling.TotalMilliseconds:F0} ms parse deadline");
            }

            var (queryOk, qname, responseOk, rname, answers, allocated) = work.Result;
            Assert.True(allocated < 1 << 20,
                $"a crafted DNS input allocated {allocated} bytes — the label walk must stay bounded");
            Assert.True(!queryOk || qname.Length <= 255, "a parsed query name escaped the 255-char bound");
            Assert.True(!responseOk || rname.Length <= 255, "a parsed response question name escaped the 255-char bound");
            Assert.True(!responseOk || answers.Count <= crafted.Length / 10 + 1, "a parsed response's answer list escaped its bound");
        }
    }

    /// <summary>The crafted names: a 64-byte label (over the 63 wire maximum), a 200-label bomb, a name with an
    /// embedded NUL inside a label, a self-referential compression pointer (a cycle), the root-only name, the
    /// longest name that fits the 255-char bound, and a response whose ancount lies (0xFFFF) over a short body.</summary>
    private static IEnumerable<byte[]> CraftedDnsNames()
    {
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([0x40, .. Enumerable.Repeat((byte)0x61, 64)])).ToArray();
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([.. Enumerable.Repeat((byte)1, 200).SelectMany(_ => new byte[] { 1, 0x61 }), 0])).ToArray();
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([3, (byte)'a', 0, (byte)'b', 0])).ToArray();
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([0xC0, 0x0C])).ToArray(); // points at itself (offset 12)
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([0])).ToArray();          // root-only: empty name
        yield return DnsHeader(0x1234, 0x0100, 1, 0, 0, 0).Concat(Question([.. Enumerable.Repeat((byte)1, 127).SelectMany(_ => new byte[] { 1, 0x61 }), 0])).ToArray();
        yield return DnsHeader(0x1234, 0x8100, 1, 0xFFFF, 0, 0).Concat(Question([3, (byte)'a', (byte)'b', (byte)'c', 0])).ToArray(); // the ancount lie
    }

    private static byte[] DnsHeader(ushort id, ushort flags, ushort qd, ushort an, ushort ns, ushort ar)
    {
        var h = new byte[12];
        h[0] = (byte)(id >> 8); h[1] = (byte)id;
        h[2] = (byte)(flags >> 8); h[3] = (byte)flags;
        h[4] = (byte)(qd >> 8); h[5] = (byte)qd;
        h[6] = (byte)(an >> 8); h[7] = (byte)an;
        h[8] = (byte)(ns >> 8); h[9] = (byte)ns;
        h[10] = (byte)(ar >> 8); h[11] = (byte)ar;
        return h;
    }

    /// <summary>A question section: the wire name plus qtype A / class IN.</summary>
    private static byte[] Question(byte[] nameWire) => [.. nameWire, 0x00, 0x01, 0x00, 0x01];

    // ---- the self-tests: the guard proves it guards, and the shrink step proves it shrinks --------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Harness_Goes_Red_On_A_Planted_Violating_Parser()
    {
        // The #621 planted-violation idiom: a parser that throws InvalidOperationException on a crafted input —
        // outside every wire contract — must make the harness report it (go red), proving the guard guards.
        var planted = PlantedViolatingTarget();
        var result = FuzzHarness.Sweep(planted, [new FuzzSeed("crafted", 7, [0xDE, 0xAD, 0xBE, 0xEF])], FuzzHarness.DefaultCasesPerTarget);

        Assert.False(result.Passed, "the harness stayed green over a planted-violating parser");
        Assert.NotEmpty(result.Failures);
        Assert.All(result.Failures, f =>
        {
            Assert.Equal("planted", f.Target);
            Assert.Contains("InvalidOperationException", f.Reason, StringComparison.Ordinal);
        });
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Harness_Minimizes_A_Crash_To_A_Small_Reproducible_Byte_String()
    {
        var planted = PlantedViolatingTarget();
        var result = FuzzHarness.Sweep(planted, [new FuzzSeed("crafted", 7, [0xDE, 0xAD, 0xBE, 0xEF])], FuzzHarness.DefaultCasesPerTarget);
        Assert.False(result.Passed);

        foreach (var failure in result.Failures)
        {
            // The shrink step's output: never longer than the mutant, still a crash (the repro), and small —
            // for this shape the minimal repro is the 3-byte DE AD 00 prefix every crashing mutant minimizes to.
            Assert.True(failure.Minimized.Length <= failure.Input.Length,
                $"the minimized input ({Convert.ToHexString(failure.Minimized)}) grew from {Convert.ToHexString(failure.Input)}");
            Assert.True(FuzzHarness.Reproduce(planted, failure.Minimized),
                $"the minimized input {Convert.ToHexString(failure.Minimized)} no longer reproduces the crash");
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0x00 }, failure.Minimized);
        }

        // The shrink step did real work: at least one crash came out smaller than it went in.
        Assert.Contains(result.Failures, f => f.Minimized.Length < f.Input.Length);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Harness_Goes_Red_On_A_Planted_Hanging_Parser()
    {
        // The second planted-violation shape: a parser that never returns on a crafted input — the harness's
        // hang branch must report it, proving the hang bound guards too. The short budget keeps the proof fast;
        // the branch is the same code the sweeps ride. #719: the short budget is storm-safe because the hang
        // classification is outcome-based — a probe the storm's pool starvation queued (never started within the
        // budget) gets the stall-class grace before a stall may read as a hang, so the "parser answers" probe
        // below cannot be misread. The defect was the harness's classification, not a product parser (the
        // storm-stalled-continuation class; no parser defect was found, so no parser regression test pins one).
        var hanging = new FuzzTarget("hanging",
        [
            new FuzzCheck("Parse", async input =>
            {
                if (input.Length > 0 && input[0] == 0xDE)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false); // never within any budget
                }
            }, []),
        ]);

        Assert.True(FuzzHarness.Reproduce(hanging, [0xDE, 0xAD], TimeSpan.FromMilliseconds(200)),
            "the hang branch stayed blind to a planted hanging parser");
        Assert.False(FuzzHarness.Reproduce(hanging, [0xBE, 0xEF], TimeSpan.FromMilliseconds(200)),
            "the hang branch fired on an input the parser answers");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Harness_Sweep_Minimizes_A_Hang_To_A_Small_Reproducible_Byte_String()
    {
        // The hang-shape path end to end (spec #666): a planted hanging parser through the full
        // Sweep→Minimize→Reproduce chain. The seam's short per-case budget keeps every hang probe fast (the
        // default 4 s budget would make the pin cost seconds per probe); the detection branch, the shrink
        // step and the repro re-check are the same code the production sweeps ride. #719: under the full-suite
        // storm this member's 200 ms budget misread the shrink step's instant-answer probes (queued behind the
        // pool's stalled load, never started) as hangs and shrank the repro to an empty byte string — the
        // classification is now outcome-based (a never-started probe gets the stall-class grace), so the short
        // budget stays the fast-pin seam and the stall margin rides the harness, not the call site.
        var hanging = new FuzzTarget("hanging",
        [
            new FuzzCheck("Parse", async input =>
            {
                if (input.Length > 0 && input[0] == 0xDE)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false); // never within any budget
                }
            }, []),
        ]);

        // The seed's first byte 0xDF is one bit flip from the hang trigger 0xDE, so case 0's exhaustive
        // BitFlip family carries exactly one hanging mutant — [0xDE, 0xAD] — and the sweep stays fast.
        var budget = TimeSpan.FromMilliseconds(200); // the hang self-test's short budget: the 30 s hang is far beyond it
        var result = FuzzHarness.Sweep(hanging, [new FuzzSeed("crafted", 7, [0xDF, 0xAD])], 1, budget);

        Assert.False(result.Passed, "the harness stayed green over a planted hanging parser");
        var failure = Assert.Single(result.Failures);
        Assert.Equal("hanging", failure.Target);
        Assert.Contains("hang", failure.Reason, StringComparison.Ordinal);

        // The shrink step's output on the hang shape: smaller than the mutant — the 1-byte trigger — and
        // still a hang under the same budget, which is what makes it a repro and not a maybe.
        Assert.True(failure.Minimized.Length < failure.Input.Length,
            $"the minimized input ({Convert.ToHexString(failure.Minimized)}) did not shrink from {Convert.ToHexString(failure.Input)}");
        Assert.Equal(new byte[] { 0xDE }, failure.Minimized);
        Assert.True(FuzzHarness.Reproduce(hanging, failure.Minimized, budget),
            $"the minimized input {Convert.ToHexString(failure.Minimized)} no longer reproduces the hang");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_Refuses_To_Run_Vacuously_Over_An_Empty_Corpus()
    {
        // A target without a committed seed is a setup error — the harness never reports "survived" over nothing.
        var ex = Assert.Throws<InvalidOperationException>(() => FuzzHarness.Sweep(FuzzWireTargets.WireTarget, [], 4));
        Assert.Contains("no committed seed", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_Refuses_To_Run_Vacuously_Over_A_Target_Without_Checks()
    {
        // The symmetric guard: a target with no checks would sweep zero checks and report Passed, so a target
        // without checks is a setup error too — the harness never runs vacuously over either empty shape.
        var ex = Assert.Throws<InvalidOperationException>(() => FuzzHarness.Sweep(new FuzzTarget("no-checks", []), FuzzWireTargets.WireSeeds, 4));
        Assert.Contains("no checks", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Case_Count_Knob_Defaults_To_The_Gate_Budget_And_Scales_With_The_Env_Var()
    {
        // The default fits the suite gate; IDNET_FUZZ_CASES scales it for the deeper extended sweep (out of the
        // gate); an unset or unparseable value never crashes the suite — it falls back to the default.
        Assert.Equal(FuzzHarness.DefaultCasesPerTarget, FuzzHarness.ResolveCaseCount(null));
        Assert.Equal(FuzzHarness.DefaultCasesPerTarget, FuzzHarness.ResolveCaseCount(""));
        Assert.Equal(FuzzHarness.DefaultCasesPerTarget, FuzzHarness.ResolveCaseCount("not-a-number"));
        Assert.Equal(FuzzHarness.DefaultCasesPerTarget, FuzzHarness.ResolveCaseCount("0"));
        Assert.Equal(FuzzHarness.DefaultCasesPerTarget, FuzzHarness.ResolveCaseCount("-5"));
        Assert.Equal(1, FuzzHarness.ResolveCaseCount("1"));
        Assert.Equal(2000, FuzzHarness.ResolveCaseCount("2000"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Sweep_Is_Deterministic_From_The_Committed_Seeds()
    {
        // AC: the seed corpus is committed and a failure reproduces from the seed alone — the same (seed, case)
        // always yields the same mutants, and the same sweep always yields the same outcome.
        foreach (var (target, seeds) in FuzzWireTargets.All)
        {
            foreach (var seed in seeds)
            {
                for (int i = 0; i < 10; i++)
                {
                    Assert.Equal(FuzzHarness.MutationsFor(seed, i), FuzzHarness.MutationsFor(seed, i));
                }
            }

            var first = FuzzHarness.Sweep(target, seeds, 12);
            var second = FuzzHarness.Sweep(target, seeds, 12);
            Assert.Equal(first.Failures.Count, second.Failures.Count);
            Assert.Equal(first.Passed, second.Passed);
        }
    }

    /// <summary>The planted-violation parser: throws <see cref="InvalidOperationException"/> on a crafted input
    /// (the DE AD prefix) — outside every wire contract, so the harness must report it as a crash.</summary>
    private static FuzzTarget PlantedViolatingTarget() => new("planted",
    [
        new FuzzCheck("Parse", input =>
        {
            if (input.Length > 2 && input[0] == 0xDE && input[1] == 0xAD)
            {
                throw new InvalidOperationException("planted violation — the harness must catch this");
            }

            return Task.CompletedTask;
        }, []),
    ]);

    // ---- the random-sample helpers ------------------------------------------------------------------------------------

    private static byte[] RandomBytes(Random rng, int len)
    {
        var b = new byte[len];
        rng.NextBytes(b);
        return b;
    }

    /// <summary>Printable ASCII text — JSON-round-trips through the framing without escape edge cases.</summary>
    private static string RandomText(Random rng)
    {
        var chars = new char[rng.Next(0, 41)];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)rng.Next(0x20, 0x7F);
        }

        return new string(chars);
    }

    private static string RandomHex(Random rng, int len)
    {
        const string hex = "0123456789abcdef";
        var chars = new char[len];
        for (int i = 0; i < len; i++)
        {
            chars[i] = hex[rng.Next(hex.Length)];
        }

        return new string(chars);
    }

    private static string RandomIp(Random rng) => $"{rng.Next(1, 255)}.{rng.Next(256)}.{rng.Next(256)}.{rng.Next(1, 255)}";

    private static string RandomVersion(Random rng) => $"2026.{rng.Next(1, 13)}.{rng.Next(1, 29)}.120000";

    private static List<string>? RandomLanAddresses(Random rng) =>
        rng.Next(3) == 0 ? null : Enumerable.Range(0, rng.Next(1, 4)).Select(_ => $"{RandomIp(rng)}:{rng.Next(1024, 65535)}").ToList();

    private static PeerEntry RandomPeerEntry(Random rng) => new()
    {
        NodeIdHex = RandomHex(rng, 32),
        PubKeyHex = RandomHex(rng, 64),
        OverlayIp = RandomIp(rng),
        OverlayIpv6 = rng.Next(2) == 0 ? null : $"fd{RandomHex(rng, 4)}:{RandomHex(rng, 4)}::{rng.Next(1, 65535):x}",
        Hostname = RandomText(rng),
        Gateway = rng.Next(2) == 0,
        LanAddresses = RandomLanAddresses(rng),
        Transport = rng.Next(2) == 0 ? "tcp" : null,
        ClientVersion = rng.Next(2) == 0 ? RandomText(rng) : null,
    };

    private static UpdateAnnouncement RandomUpdate(Random rng)
    {
        var platforms = new[] { "linux-x64", "linux-arm64", "osx-arm64", "win-x64" };
        return new UpdateAnnouncement
        {
            Version = RandomVersion(rng),
            BaseUrl = $"https://downloads.example.test/{RandomText(rng)}/",
            Artifacts = platforms.Take(rng.Next(1, platforms.Length + 1)).ToDictionary(p => p, _ => RandomHex(rng, 64)),
        };
    }

    /// <summary>A random valid control message — one of the twelve wire discriminators, every field seeded
    /// (nulls exercised on both sides of the WhenWritingNull convention), so the round trip covers the whole
    /// polymorphic surface.</summary>
    private static ControlMessage RandomControlMessage(Random rng)
    {
        var kind = rng.Next(12);
        return kind switch
        {
            0 => new Register
            {
                NodeIdHex = RandomHex(rng, 32),
                PubKeyHex = RandomHex(rng, 64),
                Hostname = RandomText(rng),
                Gateway = rng.Next(2) == 0,
                LanAddresses = RandomLanAddresses(rng),
                Transport = rng.Next(2) == 0 ? "tcp" : null,
                ClientVersion = rng.Next(2) == 0 ? RandomText(rng) : null,
                Network = RandomText(rng),
            },
            1 => new Registered
            {
                AssignedIp = RandomIp(rng),
                AssignedIpv6 = rng.Next(2) == 0 ? null : $"fd{RandomHex(rng, 4)}:{RandomHex(rng, 4)}::2",
                Peers = Enumerable.Range(0, rng.Next(0, 4)).Select(_ => RandomPeerEntry(rng)).ToList(),
                ServerVersion = rng.Next(2) == 0 ? RandomText(rng) : null,
                Subnet = rng.Next(2) == 0 ? $"100.{rng.Next(64, 128)}.0.0/16" : null,
                SubnetIpv6 = rng.Next(2) == 0 ? null : $"fd{RandomHex(rng, 4)}:{RandomHex(rng, 4)}::/48",
                Update = rng.Next(2) == 0 ? RandomUpdate(rng) : null,
                DataToken = RandomHex(rng, 64),
                GatewayApproved = rng.Next(3) == 0 ? null : rng.Next(2) == 0,
                UpdateSignPublicHex = rng.Next(2) == 0 ? RandomHex(rng, 64) : null,
            },
            2 => new PeerJoined { Peer = RandomPeerEntry(rng) },
            3 => new PeerLeft { NodeIdHex = RandomHex(rng, 32) },
            4 => new ControlPing(),
            5 => new ControlPong(),
            6 => new SelectGateway { NodeIdHex = rng.Next(2) == 0 ? RandomHex(rng, 32) : null },
            7 => new DataLinkHello { NodeIdHex = RandomHex(rng, 32), Token = RandomHex(rng, 64) },
            8 => new DataLinkAccepted(),
            9 => new UpdateNotify { Announcement = rng.Next(2) == 0 ? RandomUpdate(rng) : null },
            10 => new RekeyInit { M1 = Convert.ToBase64String(RandomBytes(rng, 80)) },
            _ => new RekeyOk { M2 = Convert.ToBase64String(RandomBytes(rng, 48)) },
        };
    }
}
