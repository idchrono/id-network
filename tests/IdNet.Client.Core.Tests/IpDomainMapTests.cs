using System.Net;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The per-session IP→domain observation map (plan exit-node-domain-rules; ported out of ExitRoutingTests by
/// plan one-routing-table #283): TTL-clamped entries, one IP mapped from several live names, lazy expiry on read + the
/// periodic sweep, the display ring and the capture round. The TUN hot path calls DomainsFor() per packet.</summary>
public class IpDomainMapTests
{
    private static readonly IPAddress One = IPAddress.Parse("93.184.216.34");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Record_Makes_The_Name_Visible_For_Every_Answered_Ip()
    {
        using var m = new IpDomainMap();
        m.Record("example.ru", [One, IPAddress.Parse("93.184.216.35")], 60);

        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One));
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(IPAddress.Parse("93.184.216.35")));
        Assert.Empty(m.DomainsFor(IPAddress.Parse("1.1.1.1"))); // never observed — unmapped traffic
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Names_Are_Normalized_Trailing_Dot_And_Case()
    {
        using var m = new IpDomainMap();
        m.Record("EXAMPLE.RU.", [One], 60);
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One)); // the same entry, not a second one

        m.Record("", [One], 60); // an empty name is dropped outright
        Assert.Single(m.DomainsFor(One));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void One_Ip_Carries_Several_Live_Names()
    {
        using var m = new IpDomainMap();
        m.Record("cdn.example.com", [One], 60);
        m.Record("static.example.net", [One], 120);

        Assert.Equal(2, m.DomainsFor(One).Count); // shared/CDN address — both names steer it (the table orders its rows)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Re_Recording_A_Name_Refreshes_Its_Expiry()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 60); // a one-second floor so the test can age entries out fast
        m.Record("example.ru", [One], 3600); // clamped to the cap...

        await Wait.SettleAsync(TimingBudget.Beat(60), () => m.DomainsFor(One).Count == 1); // ...but past the effective TTL? No — capped at 60 s, still live across the 1.2 s window:
        Assert.Single(m.DomainsFor(One));

        m.Record("example.ru", [One], 3600); // a re-resolve refreshes it (the resolver keeps answering)
        await Wait.SettleAsync(TimingBudget.Beat(60), () => m.DomainsFor(One).Count == 1);
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One)); // one entry, not two — refreshed in place
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Expired_Names_Stop_Matching_And_Sweep_Drops_Empty_Ips()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // tiny TTLs — the test ages entries out in ~3 s
        m.Record("example.ru", [One], 60); // clamped to 2 s

        Assert.Single(m.DomainsFor(One));
        await Wait.UntilAsync(() => m.DomainsFor(One).Count == 0, TimingBudget.Beat(125)); // the old 2.5 s sleep past the tiny 2 s TTL — wait for the lazy expiry instead

        Assert.Empty(m.DomainsFor(One)); // lazily expired on read — no sweeper needed for correctness
        m.Sweep();                       // the periodic pass drops the now-empty IP outright...
        Assert.Empty(m.DomainsFor(One)); // ...and a fresh record starts clean again:
        m.Record("example.ru", [One], 60);
        Assert.Single(m.DomainsFor(One));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Ttls_Below_The_Floor_Are_Clamped_Up()
    {
        using var m = new IpDomainMap(minTtlSeconds: 5, maxTtlSeconds: 60);
        m.Record("example.ru", [One], 1); // a 1 s answer would churn the map — clamped to the floor

        await Wait.SettleAsync(TimingBudget.Beat(125), () => m.DomainsFor(One).Count == 1); // well past the raw TTL…
        Assert.Single(m.DomainsFor(One)); // …but inside the floored one: still live at ~2.5 s < 5 s
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Recent_Keeps_Newest_First_And_Caps_At_Limit()
    {
        using var m = new IpDomainMap();
        for (var i = 0; i < IpDomainMap.RecentLimit + 5; i++) // overflow the ring on purpose
        {
            m.Record($"site{i}.example", [IPAddress.Parse("1.2.3." + (i % 4))], 60);
        }

        var recent = m.Recent;
        Assert.Equal(IpDomainMap.RecentLimit, recent.Count);                    // capped — a display ring, not history
        Assert.Equal($"site{IpDomainMap.RecentLimit + 4}.example", recent[0].Domain); // newest first: the last answer recorded
        Assert.Equal("1.2.3." + ((IpDomainMap.RecentLimit + 4) % 4), recent[0].FirstIp);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task LiveNameCount_Counts_Only_Live_Mappings()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 60); // a one-second floor so the test can age entries out fast
        Assert.Equal(0, m.LiveNameCount);

        m.Record("live.example", [One], 30);            // stays live for half a minute...
        m.Record("dead.example", [IPAddress.Parse("8.8.4.4")], 1); // ...this one expires almost immediately (TTL floor)

        Assert.Equal(2, m.LiveNameCount);
        await Wait.UntilAsync(() => m.LiveNameCount == 1, TimingBudget.Beat(60)); // the old 1.15 s sleep past the short TTL — wait for the aged-out count instead
        Assert.Equal(1, m.LiveNameCount); // the short-TTL name aged out; only what still steers traffic is counted
    }

    // ---- capture registry (plan exit-node-domain-capture): history for rule creation, never a routing input -------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Registry_Counts_Every_Answer_And_Tracks_First_Last_Seen()
    {
        using var m = new IpDomainMap();
        Assert.Equal(0, m.CaptureCount);
        Assert.Empty(m.CapturedDomains());

        var before = DateTime.UtcNow;
        m.Record("example.ru", [One], 60);                       // first answer…
        Thread.Sleep(20);                                        // …a measurable gap so first < last is real, not a clock artifact
        m.Record("EXAMPLE.RU.", [IPAddress.Parse("93.184.216.35")], 60); // same name (normalized), second answer…
        m.Record("other.net", [One], 60);                        // …and an unrelated one

        var snap = m.CapturedDomains();
        Assert.Equal(2, m.CaptureCount);                          // unique names — the shared IP does not double-count example.ru
        var ex = snap.Single(d => d.Domain == "example.ru");      // newest first: other.net (just recorded) leads…
        Assert.Equal("other.net", snap[0].Domain);                // …and case/trailing-dot normalization collapsed both answers into one entry
        Assert.Equal(2, ex.Count);                                // every resolver answer counts — high-frequency names stand out in the UI
        Assert.True(ex.FirstSeenUtc >= before && ex.LastSeenUtc >= ex.FirstSeenUtc, "first/last-seen must be sane UTC timestamps");

        m.Record("example.ru", [One], 60);                        // a third answer bumps only its own count…
        snap = m.CapturedDomains();                               // …and moves it to the front (LRU by last-seen)
        Assert.Equal(3, snap.Single(d => d.Domain == "example.ru").Count);
        Assert.Equal("example.ru", snap[0].Domain);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Capture_Is_History_Not_Routing_Ttl_Expiry_Never_Removes_It()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // tiny TTLs — the routing entries age out in ~3 s…
        m.Record("example.ru", [One], 60);

        await Wait.UntilAsync(() => m.DomainsFor(One).Count == 0, TimingBudget.Beat(125)); // the old 2.5 s sleep past the tiny TTL — wait for the lazy expiry instead
        Assert.Empty(m.DomainsFor(One));   // …the LIVE mapping is gone (TTL expiry, exactly as before this feature)…
        Assert.Equal(1, m.CaptureCount);   // …but the capture entry survives — it is history for the user, not a steering input

        m.ClearCapture();                  // and Clear empties ONLY the round…
        Assert.Empty(m.CapturedDomains());
        Assert.Equal(0, m.CaptureCount);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Clear_Does_Not_Touch_The_Live_Routing_Mappings()
    {
        using var m = new IpDomainMap(); // default TTLs — the live entries outlive this test by a wide margin
        m.Record("example.ru", [One], 60);

        m.ClearCapture();                 // mid-session Clear (UI/CLI) must not disturb what is steering traffic right now…
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One));                  // …the live mapping is untouched…
        Assert.Single(m.LiveIps());                                             // …and the per-destination router's universe keeps working

        m.Record("other.net", [IPAddress.Parse("8.8.4.4")], 60);                 // a fresh round starts recording again after the clear
        var snap = m.CapturedDomains();
        var survivor = Assert.Single(snap);                                     // only post-clear names — example.ru's pre-clear history is gone by design (xUnit2013: Single asserts the count AND yields the one entry)
        Assert.Equal("other.net", survivor.Domain);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Registry_Is_Lru_Capped_By_LastSeen()
    {
        using var m = new IpDomainMap(captureLimit: 3); // a tiny cap so the eviction is observable in one test
        m.Record("a.example", [One], 60);
        m.Record("b.example", [IPAddress.Parse("9.9.9.9")], 60);
        m.Record("c.example", [IPAddress.Parse("149.154.160.1")], 60); // at the cap: a, b, c

        Thread.Sleep(20);
        m.Record("a.example", [One], 60);   // touch 'a' — it is now the most recently seen…
        Thread.Sleep(20);
        m.Record("d.example", [IPAddress.Parse("1.1.1.53")], 60); // …so inserting a fourth evicts 'b', the OLDEST last-seen

        var domains = m.CapturedDomains().Select(d => d.Domain).ToHashSet();
        Assert.Equal(3, m.CaptureCount);    // bounded — never grows past the cap…
        Assert.Equal(new HashSet<string>(["a.example", "c.example", "d.example"]), domains); // …and 'b' (untouched longest) is what went

        for (var i = 0; i < 50; i++)
        {
            m.Record($"chatty{i}.example", [One], 60); // a chatty resolver keeps the cap, not the memory
        }

        Assert.Equal(3, m.CaptureCount);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Registry_Is_Thread_Safe_Under_Concurrent_Records()
    {
        using var m = new IpDomainMap();
        const int threads = 8, perThread = 250;

        // The expected outcome computed from the SAME expression the workers use — no hand-waved arithmetic:
        var hotCount = 0;
        var uniqueNames = new HashSet<string>();
        for (var t = 0; t < threads; t++)
        {
            for (var i = 0; i < perThread; i++) // a shared hot name + one private per thread: the dedup must hold under contention
            {
                if (i % 7 == 0)
                {
                    hotCount++;
                }
                else
                {
                    uniqueNames.Add($"t{t}-{i}.example");
                }
            }
        }

        Parallel.For(0, threads, t =>
        {
            for (var i = 0; i < perThread; i++)
            {
                m.Record(i % 7 == 0 ? "hot.example" : $"t{t}-{i}.example", [One], 60);
            }
        });

        var snap = m.CapturedDomains();
        Assert.Equal(uniqueNames.Count + 1, snap.Count); // every unique name exactly once…
        Assert.Equal(hotCount, snap.Single(d => d.Domain == "hot.example").Count); // …and the shared one's count is exact — no lost updates under contention
    }

    // ---- #446: Record racing the removers (Sweep/LiveIps) of the same IP ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Record_Racing_A_Sweep_Of_The_Same_Ip_Keeps_The_New_Name()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1); // a one-second floor so the test can age the old name out fast
        m.Record("old.example", [One], 1);
        Thread.Sleep(1_200); // old.example's entry expires — the list is one sweep away from being dropped

        // The seam runs the periodic sweep inside Record's fetch→lock window (#446): the sweep empties the very
        // list Record just fetched and drops the IP — the fresh answer must land in the list that is still mapped.
        var swept = false;
        m.AfterListFetchedForTest = _ =>
        {
            if (swept) { return; } // one-shot: uniform across the three tests — the LiveIps remover below drops EVERY empty list it meets, so an unguarded second call would spin the re-fetch loop; a second Sweep would converge (it drops only lists whose expired entries it just removed), but the identical shape keeps the guard simple
            swept = true;
            m.Sweep();
        };
        m.Record("new.example", [One], 300);

        Assert.Contains("new.example", m.DomainsFor(One)); // the DNS answer survived the race — it steers again at once
        Assert.Contains(One, m.LiveIps());                 // …and the IP is in the per-destination router's universe
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Record_Racing_LiveIps_Of_The_Same_Ip_Keeps_The_New_Name()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1);
        m.Record("old.example", [One], 1);
        Thread.Sleep(1_200);

        // The same interleaving with LiveIps() as the remover — LocalExitRouter runs it after every DNS answer, so a
        // short-TTL CDN name re-resolves right at expiry, when its list is about to empty (#446's live hit).
        var swept = false;
        m.AfterListFetchedForTest = _ =>
        {
            if (swept) { return; }
            swept = true;
            m.LiveIps();
        };
        m.Record("new.example", [One], 300);

        Assert.Contains("new.example", m.DomainsFor(One));
        Assert.Contains(One, m.LiveIps());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Remover_Of_The_Older_List_Never_Removes_The_Newer_List_Mapped_For_The_Same_Ip()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1);
        m.Record("old.example", [One], 1);
        Thread.Sleep(1_200);

        // Interleaving B (#446): a remover drops the older list while Record holds the reference it fetched — the
        // newer list mapped for the IP afterwards must keep its entry, through every remover pass that follows.
        var dropped = false;
        m.AfterListFetchedForTest = _ =>
        {
            if (dropped) { return; }
            dropped = true;
            m.Sweep(); // empties and drops the older list Record fetched — the key leaves the map
        };
        m.Record("new.example", [One], 300);   // re-fetches: the newer list is mapped and keeps the new name…
        m.Record("newer.example", [One], 300); // …and the next answer for the IP joins the SAME newer list

        m.LiveIps(); // remover passes from here on — they must never remove a list they did not inspect
        m.Sweep();

        Assert.Contains("new.example", m.DomainsFor(One));   // the newer list kept its entry through both passes…
        Assert.Contains("newer.example", m.DomainsFor(One)); // …and both names still steer the IP
        Assert.Contains(One, m.LiveIps());
    }
}
