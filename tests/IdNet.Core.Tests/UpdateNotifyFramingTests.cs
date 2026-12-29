using System.Text;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The update-push frame (plan update-push-on-publish): <see cref="UpdateNotify"/> framing — round-trip with and
/// without an announcement, and mixed-version tolerance: the discriminator lands in this build's parseable set while a
/// genuinely unknown one is still skipped as <see cref="ControlUnknown"/> on the same live stream (the generic skip that
/// lets an old client survive the push until its next reconnect).</summary>
public class UpdateNotifyFramingTests
{
    private static readonly UpdateAnnouncement Announcement = new()
    {
        Version = "2099.12.31.235959",
        BaseUrl = "http://203.0.113.7:8789/downloads/", // the server's public downloads root, as announced (plan client-auto-update)
        Artifacts = new Dictionary<string, string> { ["linux-x64"] = "aabbccdd", ["osx-arm64"] = "ddeeff00" },
    };

    /// <summary>Content equality — the record's synthesized Equals compares the Artifacts dictionary by reference (fresh instances per deserialization), so tests compare fields.</summary>
    private static bool SameAnnouncement(UpdateAnnouncement? a, UpdateAnnouncement b) =>
        a is not null && a.Version == b.Version && a.BaseUrl == b.BaseUrl
        && a.Artifacts.Count == b.Artifacts.Count && b.Artifacts.All(kv => a.Artifacts.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static async Task<ControlMessage?> RoundTripAsync(ControlMessage msg)
    {
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        ms.Position = 0;
        return await ControlFraming.ReadAsync(ms, CancellationToken.None);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateNotify_Framing_RoundTrips_With_And_Without_Announcement()
    {
        var back = Assert.IsType<UpdateNotify>(await RoundTripAsync(new UpdateNotify { Announcement = Announcement }));
        Assert.True(SameAnnouncement(back.Announcement, Announcement));

        // A null announcement is omitted from the wire (WhenWritingNull) — the same convention as Registered.Update,
        // so an old client's JSON reader never even sees the property.
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new UpdateNotify(), CancellationToken.None);
        var json = Encoding.UTF8.GetString(ms.ToArray()[4..]);
        Assert.Contains("\"t\":\"update-notify\"", json);
        Assert.DoesNotContain("\"announcement\"", json);
        var cleared = Assert.IsType<UpdateNotify>(await RoundTripAsync(new UpdateNotify()));
        Assert.Null(cleared.Announcement); // null = downloads switched off (the client clears its offer)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateNotify_Is_Parseable_And_Unknown_Discriminators_Still_Skip_On_A_Live_Stream()
    {
        // This build's side of the mixed-version contract: "update-notify" is in KnownTypes (parsed, not skipped), while a
        // discriminator this build predates still becomes ControlUnknown without killing the link — exactly what an OLD client
        // does with our UpdateNotify push (skips it and keeps its session; reconnect-only detection there by design).
        var future = Encoding.UTF8.GetBytes("""{"t":"some-future-message","x":1}""");
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new UpdateNotify { Announcement = Announcement }, CancellationToken.None);
        var frame = new byte[4 + future.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, future.Length);
        future.CopyTo(frame.AsSpan(4));
        await ms.WriteAsync(frame, CancellationToken.None); // the unknown type in the middle: skipped, stream stays readable
        await ControlFraming.WriteAsync(ms, new UpdateNotify(), CancellationToken.None);
        ms.Position = 0;

        var first = Assert.IsType<UpdateNotify>(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // ours parses — not ControlUnknown
        Assert.True(SameAnnouncement(first.Announcement, Announcement));
        Assert.Equal("some-future-message", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);
        var last = Assert.IsType<UpdateNotify>(await ControlFraming.ReadAsync(ms, CancellationToken.None)); // link survived the skip
        Assert.Null(last.Announcement);
    }
}
