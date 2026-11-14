using System.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's admin bind opt-in (<c>--web-host</c> / <c>IDNET_WEB_HOST</c>): flag &gt; env &gt; 127.0.0.1, IP
/// literals only, a missing or unparsable value is a startup usage error (a typo must never quietly fall back to
/// loopback while the operator believes the UI is reachable). Pure resolution rules — the live bind is covered by
/// <see cref="MeshListenerWebApiTests"/> (explicit host, wildcard coverage) and the CLI suite (the real binary).
/// The process-wide env var is not read here: the value is passed in, exactly like the other internal arg resolvers.</summary>
public sealed class WebHostArgTests
{
    [Fact]
    public void Default_Is_Loopback_And_Not_Configured()
    {
        var r = WebHostArg.Resolve([], null);
        Assert.Equal(IPAddress.Loopback, r.Address);
        Assert.False(r.Configured);
        Assert.Null(r.Source);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Flag_Wins_Over_Env()
    {
        var r = WebHostArg.Resolve(["--web-host", "0.0.0.0"], "192.168.1.10");
        Assert.Equal(IPAddress.Any, r.Address);
        Assert.True(r.Configured);
        Assert.Equal(WebHostArg.Flag, r.Source);
        Assert.Null(r.Error);
    }

    [Fact]
    public void Env_Is_Used_When_The_Flag_Is_Absent_And_Is_Trimmed()
    {
        var r = WebHostArg.Resolve([], "  192.168.1.10  ");
        Assert.Equal(IPAddress.Parse("192.168.1.10"), r.Address);
        Assert.True(r.Configured);
        Assert.Equal(WebHostArg.EnvVar, r.Source);
        Assert.Null(r.Error);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    public void Any_Valid_Ip_Literal_Is_Accepted(string value)
    {
        var r = WebHostArg.Resolve(["--web-host", value], null);
        Assert.Equal(IPAddress.Parse(value), r.Address);
        Assert.Null(r.Error);
    }

    [Theory]
    [InlineData("localhost")]  // a name would need DNS at startup — only literals are allowed
    [InlineData("192.168.1.999")]
    [InlineData("")]
    public void An_Invalid_Flag_Value_Is_A_Usage_Error_Instead_Of_A_Loopback_Fallback(string value)
    {
        var r = WebHostArg.Resolve(["--web-host", value], null);
        Assert.NotNull(r.Error);
        Assert.Equal(WebHostArg.Flag, r.Source);
        Assert.Contains("is not an IP address", r.Error);
        Assert.Equal(IPAddress.Loopback, r.Address); // never used: Serve exits 2 on Error
    }

    [Fact]
    public void A_Missing_Flag_Value_Is_A_Usage_Error()
    {
        var r = WebHostArg.Resolve(["--web-host"], null);
        Assert.Equal($"error: {WebHostArg.Flag} needs a HOST argument", r.Error);
    }

    [Fact]
    public void An_Invalid_Env_Value_Is_A_Usage_Error_Naming_The_Env_Var()
    {
        var r = WebHostArg.Resolve([], "not-an-ip");
        Assert.NotNull(r.Error);
        Assert.Contains(WebHostArg.EnvVar, r.Error);
        Assert.Contains("is not an IP address", r.Error);
    }

    [Fact]
    public void Blank_Env_Reads_As_Unset()
    {
        var r = WebHostArg.Resolve([], "   ");
        Assert.Equal(IPAddress.Loopback, r.Address);
        Assert.False(r.Configured);
        Assert.Null(r.Error);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.2", true)]   // all of 127/8 is loopback
    [InlineData("::1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("192.168.1.10", false)]
    public void Loopback_Classifies_The_Banner_Hint(string value, bool expected) =>
        Assert.Equal(expected, WebHostArg.IsLoopback(IPAddress.Parse(value)));

    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("::", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.10", false)]
    public void Wildcard_Is_Only_The_Any_Addresses(string value, bool expected) =>
        Assert.Equal(expected, WebHostArg.IsWildcard(IPAddress.Parse(value)));
}
