using IdNet.Client;
using Xunit;

namespace IdNet.Tests;

/// <summary>The host opt-in decision behind the single-instance control channel (plan android-web-ui-parity task 01):
/// the PURE half of <see cref="InstanceChannels.Create"/> pinned for all four shapes without a device or any process-wide
/// mutation, plus the inert channel's contract (owner-by-declaration, binds nothing, refuses hand-offs with an
/// explanation). The OS-bound halves (<c>Create()</c>'s per-OS picks) stay covered by UnixInstanceChannelTests.</summary>
public class InstanceChannelsOptInTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null, false, true)]   // desktop default: automatic → channel on
    [InlineData(null, true, false)]   // Android default: inert — the app process is already single-instance
    [InlineData(true, true, true)]    // an Android host that really wants the channel opts in
    [InlineData(false, false, false)] // and any host can force it off
    public void UseChannelFor_Decision(bool? enabled, bool isAndroid, bool expected) =>
        Assert.Equal(expected, InstanceChannels.UseChannelFor(enabled, isAndroid));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Inert_Channel_Declares_Ownership_And_Binds_Nothing()
    {
        using var channel = new InertInstanceChannel();

        channel.TryBind(); // no endpoint, no socket file — must simply return
        Assert.True(channel.OwnsInstance); // hosts run their normal startup path as if they had won the bind
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Inert_Channel_HandOff_Explains_Why_It_Cannot_Deliver()
    {
        using var channel = new InertInstanceChannel();

        var ex = Assert.Throws<InvalidOperationException>(() => channel.SendUrl("idnet://join/x"));
        Assert.Contains("disabled", ex.Message);
    }
}
