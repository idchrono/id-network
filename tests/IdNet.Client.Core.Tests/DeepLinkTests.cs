using IdNet.Client;
using Xunit;

namespace IdNet.Tests;

/// <summary>Phase 5 (plan join-links): the idnet:// deep-link parser — the join page's "Open in idnet app"
/// button fires idnet://join?url=&lt;config url&gt;; the desktop client rewrites it to --config URL.</summary>
public class DeepLinkTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigUrl_Extracts_The_Url_Query_Param()
    {
        Assert.Equal(
            "http://10.0.0.9:8888/join/K3y4T0kEnV1L2k/config",
            DeepLink.ConfigUrl("idnet://join?url=http%3A%2F%2F10.0.0.9%3A8888%2Fjoin%2FK3y4T0kEnV1L2k%2Fconfig"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigUrl_Extracts_The_Url_Query_Param_Uncoded()
    {
        // some shells/desktops pass the inner url un-escaped; ParseQueryString still finds the param
        Assert.Equal(
            "http://10.0.0.9:8888/join/K3y4T0kEnV1L2k/config",
            DeepLink.ConfigUrl("idnet://join?url=http://10.0.0.9:8888/join/K3y4T0kEnV1L2k/config"));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("idnet://join")]                       // no url param
    [InlineData("idnet://join?url=")]                  // empty url param
    [InlineData("idnet://join?other=1")]               // wrong param
    [InlineData("http://10.0.0.9:8888/join/X")]        // not the idnet scheme
    [InlineData("idnet://")]                           // no authority, no query
    public void ConfigUrl_Rejects_Unusable_Links(string? link) => Assert.Null(DeepLink.ConfigUrl(link));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ConfigUrl_Is_Case_Insensitive_On_The_Scheme() =>
        Assert.Equal("http://s:1/join/t/config", DeepLink.ConfigUrl("IDNET://join?url=http://s:1/join/t/config"));
}
