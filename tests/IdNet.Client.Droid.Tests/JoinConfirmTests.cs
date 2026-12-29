using IdNet.Client.Droid;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Android join confirmation's pure half (#211): the deep link fires from any web page and the fetch burns
/// the one-time token, so the confirmation names the exact target host BEFORE any request. The dialog itself is
/// Android-only (device check in the task file); everything testable — the host line and the message — lives in
/// JoinConfirm, linked into this assembly like ApkUpdate.cs.</summary>
public class JoinConfirmTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("http://vps.example.com:8787/join/AbCdef1234567890123456/config", "vps.example.com:8787")] // the join page's real shape — port matters
    [InlineData("https://net.example/join/abc/config", "net.example")]                                        // default port is not repeated
    [InlineData("http://192.168.1.42:7443/cfg.json", "192.168.1.42:7443")]                                    // plain config urls too
    [InlineData("not a url", "not a url")]                                                                    // unparseable: the raw string is still the honest target line
    public void HostOf_Names_The_Target(string url, string expected)
        => Assert.Equal(expected, JoinConfirm.HostOf(url));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Body_Names_The_Host_And_Keeps_The_Token_Out()
    {
        const string url = "http://vps.example.com:8787/join/AbCdef1234567890123456/config";
        var body = JoinConfirm.Body(url);
        Assert.Contains("vps.example.com:8787", body); // #211: the whole point — the user sees WHERE the link points before anything is sent
        Assert.DoesNotContain("AbCdef1234567890123456", body); // the confirmation never echoes the credential back
        Assert.Contains("cancel keeps it usable", body); // and says why confirming first is safe
    }
}
