using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Storage;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups step 5: the Linux slot table that ties an app group's exit node to a SNAT source-port range.
/// Slots 1–15 go to the distinct nodes of the routes in group order, stay with their node while it is used, keep answering their old
/// node once freed (its open connections) until reused — never-used slots first, then the oldest-freed; a 16th node rides slot 0 with
/// one warning, and the slotless ids ride the snapshot as <see cref="AppGatewaySlots.OverflowNodes"/> (spec #370). The engine's
/// side reads a node back from a port (<see cref="AppGatewaySlots.GatewayForPort"/>); the scope watcher's
/// side reads an app's mark (<see cref="AppGatewaySlots.MarkFor"/>). Pure — no kernel, no clock.</summary>
public sealed class AppGatewaySlotsTests
{
    private readonly List<string> _warnings = [];

    private AppGatewaySlots NewSlots() => new(_warnings.Add);

    /// <summary>One app per node ("app-&lt;node&gt;"), one gateway row per node, in the given order.</summary>
    private static AppRoutes Nodes(params string[] nodes) =>
        AppRoutes.FromRules([.. nodes.Select(n => new RoutingSettings.RuleRecord(n, "app", $"app-{n}", "gateway", n))]);

    private static int Port(int slot) => Rt.AppPortRange(slot).First + 7; // somewhere inside the slot's range

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Without_Routes_No_Port_Has_An_Opinion()
    {
        var slots = NewSlots();
        Assert.Empty(slots.OverflowNodes); // spec #370: no session state yet — nothing overflows

        Assert.All(Enumerable.Range(0, Rt.AppSlots), k => Assert.Null(slots.GatewayForPort(Port(k))));
        Assert.Equal(0, slots.SlotOf("gw-a"));
        slots.Update(AppRoutes.Empty);
        Assert.Null(slots.GatewayForPort(Port(1)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Slots_Go_To_The_Distinct_Nodes_In_Group_Order()
    {
        var slots = NewSlots();
        var routes = AppRoutes.FromRules(
        [
            new RoutingSettings.RuleRecord("video", "app", "org.example.video", "gateway", "gw-b"),
            new RoutingSettings.RuleRecord("browsers", "app", "firefox", "gateway", "gw-a"),
            new RoutingSettings.RuleRecord("browsers-2", "app", "chromium", "gateway", "gw-a"),
            new RoutingSettings.RuleRecord("more-video", "app", "org.example.tv", "gateway", "gw-b"), // the same node again: no second slot
            new RoutingSettings.RuleRecord("apps", "app", "org.example.notes", "gateway"),              // a gateway row with no node (hand-edited): never a slot
            new RoutingSettings.RuleRecord("direct", "app", "org.example.maps", "local"),
        ]);

        slots.Update(routes);

        Assert.Equal(1, slots.SlotOf("gw-b")); // first in group order
        Assert.Equal(2, slots.SlotOf("gw-a"));
        Assert.Equal("gw-b", slots.GatewayForPort(Port(1)));
        Assert.Equal("gw-a", slots.GatewayForPort(Port(2)));
        Assert.Null(slots.GatewayForPort(Port(0))); // range 0: non-app traffic and groups without a node
        Assert.All(Enumerable.Range(3, 13), k => Assert.Null(slots.GatewayForPort(Port(k)))); // never used
        Assert.Empty(_warnings);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Node_Keeps_Its_Slot_Across_Route_Updates_And_A_Freed_Slot_Still_Answers_Its_Old_Node()
    {
        var slots = NewSlots();
        slots.Update(Nodes("gw-a", "gw-b"));
        Assert.Equal((1, 2), (slots.SlotOf("gw-a"), slots.SlotOf("gw-b")));

        slots.Update(Nodes("gw-b", "gw-c")); // gw-a's group moved to gw-c; gw-b now comes first in group order

        Assert.Equal(2, slots.SlotOf("gw-b"));                 // sticky — group order does not reshuffle
        Assert.Equal(3, slots.SlotOf("gw-c"));                 // a never-used slot, not gw-a's freed one
        Assert.Equal(0, slots.SlotOf("gw-a"));                 // no app is marked for it any more…
        Assert.Equal("gw-a", slots.GatewayForPort(Port(1)));   // …but its open connections still leave through it

        slots.Update(Nodes("gw-b", "gw-c", "gw-a"));           // back again: it reclaims its own slot, nothing is re-pointed
        Assert.Equal((1, 2, 3), (slots.SlotOf("gw-a"), slots.SlotOf("gw-b"), slots.SlotOf("gw-c")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Freed_Slots_Are_Reused_Oldest_Freed_First_Once_No_Slot_Is_Left_Unused()
    {
        var slots = NewSlots();
        string[] all = [.. Enumerable.Range(1, 15).Select(i => $"n{i}")]; // fill every node slot first: only then does reuse kick in
        slots.Update(Nodes(all));
        Assert.Equal(Enumerable.Range(1, 15), all.Select(slots.SlotOf));

        slots.Update(Nodes([.. all.Except(["n3"])]));         // n3 freed first…
        slots.Update(Nodes([.. all.Except(["n3", "n6"])]));   // …then n6
        Assert.Equal("n3", slots.GatewayForPort(Port(3)));
        Assert.Equal("n6", slots.GatewayForPort(Port(6)));

        slots.Update(Nodes([.. all.Except(["n3", "n6"]), "x"]));
        Assert.Equal(3, slots.SlotOf("x"));                     // the oldest-freed slot
        Assert.Equal("x", slots.GatewayForPort(Port(3)));       // n3's surviving connections now follow x (the documented reuse risk)
        Assert.Equal("n6", slots.GatewayForPort(Port(6)));

        slots.Update(Nodes([.. all.Except(["n3", "n6"]), "x", "y"]));
        Assert.Equal(6, slots.SlotOf("y"));
        Assert.Empty(_warnings);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Fifteen_Nodes_All_Hold_Slots_No_Warning_No_Overflow() // spec #370's ceiling: exactly the slot count stays quiet
    {
        var slots = NewSlots();
        string[] all = [.. Enumerable.Range(1, 15).Select(i => $"n{i}")];

        slots.Update(Nodes(all));
        slots.Update(Nodes(all)); // every watcher tick re-reads the routes: still nothing to say

        Assert.Equal(Enumerable.Range(1, 15), all.Select(slots.SlotOf));
        Assert.Empty(slots.OverflowNodes);
        Assert.Empty(_warnings); // the warning is for "more than 15" — 15 must not fire it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void More_Than_Fifteen_Nodes_Ride_Slot_0_With_One_Warning()
    {
        var slots = NewSlots();
        string[] sixteen = [.. Enumerable.Range(1, 16).Select(i => $"n{i}")];
        var routes = Nodes(sixteen);

        slots.Update(routes);
        slots.Update(routes); // every watcher tick re-reads the routes: still one warning

        Assert.Equal(Enumerable.Range(1, 15), sixteen.Take(15).Select(slots.SlotOf)); // the first 15 by group order
        Assert.Equal(0, slots.SlotOf("n16"));
        Assert.Equal(Rt.AppTunnelMark(0), slots.MarkFor("app-n16", routes)); // slot 0: no app opinion, the rules decide
        Assert.Equal(Rt.AppTunnelMark(15), slots.MarkFor("app-n15", routes));
        var warning = Assert.Single(_warnings);
        Assert.Contains("more than 15 exit nodes", warning);
        Assert.Contains("n16", warning);
        Assert.Equal(["n16"], slots.OverflowNodes); // spec #370: the slotless ids ride the snapshot

        slots.Update(Nodes([.. sixteen.Take(15)])); // n16's row goes away: overflow resolves with NO slot change — the list must still republish
        Assert.Empty(slots.OverflowNodes);
        Assert.Single(_warnings);

        slots.Update(Nodes([.. sixteen.Except(["n2"])])); // a slot frees up: the node without one takes it, none overflows now
        Assert.Equal(2, slots.SlotOf("n16"));
        Assert.Empty(slots.OverflowNodes);
        Assert.Single(_warnings); // the warning stays one per session
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0, null)]
    [InlineData(1023, null)]     // below the slot space
    [InlineData(1024, null)]     // range 0 starts
    [InlineData(5055, null)]     // range 0 ends
    [InlineData(5056, "n1")]     // slot 1 starts
    [InlineData(9087, "n1")]
    [InlineData(9088, "n2")]
    [InlineData(13119, "n2")]
    [InlineData(13120, "n3")]
    [InlineData(17151, "n3")]
    [InlineData(17152, "n4")]
    [InlineData(21183, "n4")]
    [InlineData(21184, "n5")]
    [InlineData(25215, "n5")]
    [InlineData(25216, "n6")]
    [InlineData(29247, "n6")]
    [InlineData(29248, "n7")]
    [InlineData(33279, "n7")]
    [InlineData(33280, "n8")]
    [InlineData(37311, "n8")]
    [InlineData(37312, "n9")]    // spec #370: the new slots 9–15 answer their nodes too
    [InlineData(41343, "n9")]
    [InlineData(41344, "n10")]
    [InlineData(45375, "n10")]
    [InlineData(45376, "n11")]
    [InlineData(49407, "n11")]
    [InlineData(49408, "n12")]
    [InlineData(53439, "n12")]
    [InlineData(53440, "n13")]
    [InlineData(57471, "n13")]
    [InlineData(57472, "n14")]
    [InlineData(61503, "n14")]
    [InlineData(61504, "n15")]
    [InlineData(65535, "n15")]   // slot 15 ends at the last port — the exact tiling, no clamp
    [InlineData(65536, null)]
    public void Gateway_For_Port_Follows_The_Range_Boundaries(int port, string? node)
    {
        var slots = NewSlots();
        slots.Update(Nodes([.. Enumerable.Range(1, 15).Select(i => $"n{i}")]));

        Assert.Equal(node, slots.GatewayForPort(port));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Marks_Per_App_Kind_With_The_Desktop_Suffix_Tolerated_On_Either_Side()
    {
        var slots = NewSlots();
        var routes = AppRoutes.FromRules(
        [
            new RoutingSettings.RuleRecord("eu", "app", "firefox.desktop", "gateway", "gw-eu"),
            new RoutingSettings.RuleRecord("us", "app", "org.telegram.desktop", "gateway", "gw-us"),
            new RoutingSettings.RuleRecord("apps", "app", "org.example.notes", "gateway"), // named, but no node: no mark of its own
            new RoutingSettings.RuleRecord("direct", "app", "code", "local"),
        ]);
        slots.Update(routes);

        Assert.Equal(Rt.AppTunnelMark(1), slots.MarkFor("firefox", routes));               // tunnel app with a node → its slot's mark
        Assert.Equal(Rt.AppTunnelMark(2), slots.MarkFor("org.telegram.desktop", routes));  // an id that legitimately ends in .desktop
        Assert.Null(slots.MarkFor("org.example.notes", routes));                           // a gateway row with no node (hand-edited): no mark — the rules decide
        Assert.Equal(Rt.AppLocalMark, slots.MarkFor("code.desktop", routes));              // "this device" → the local mark
        Assert.Null(slots.MarkFor("org.example.other", routes));                           // in no row: not marked at all
        Assert.Equal(0x14945, slots.MarkFor("firefox", routes));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Concurrent_Readers_Only_Ever_See_A_Whole_Table()
    {
        var slots = NewSlots();
        using var stop = new CancellationTokenSource();
        var seen = new HashSet<string>();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                for (var k = 0; k < Rt.AppSlots; k++)
                {
                    if (slots.GatewayForPort(Port(k)) is { } node)
                    {
                        lock (seen)
                        {
                            seen.Add(node);
                        }
                    }
                }
            }
        });

        for (var i = 0; i < 500; i++)
        {
            slots.Update(i % 2 == 0 ? Nodes("gw-a", "gw-b") : Nodes("gw-c"));
        }

        await stop.CancelAsync();
        await reader.WaitAsync(TimeSpan.FromSeconds(10)); // a torn table would have thrown (index out of range) or answered a foreign id
        Assert.Subset(new HashSet<string> { "gw-a", "gw-b", "gw-c" }, seen);
    }
}
