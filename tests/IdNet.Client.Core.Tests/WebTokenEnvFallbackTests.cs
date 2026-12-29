using IdNet.Client.App;
using IdNet.Client.Cli;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan deploy-scripts-token-and-trust-proxy: start-up resolves the web UI token as explicit --web-token > env
/// IDNET_WEB_TOKEN (trimmed; blank reads as unset so auto-generate stays possible) > generated at start — so systemd units
/// can keep the token out of argv via EnvironmentFile. Pinned through Parse's getEnv seam (env vars are process-wide and
/// the suite runs in parallel). The seam is keyed on IDNET_WEB_TOKEN: a blanket fake would also feed garbage to the other
/// env fallbacks (an invalid IDNET_LOG_LEVEL value is a usage error).</summary>
public sealed class WebTokenEnvFallbackTests
{
    private const string Usage = "usage: idnet-test";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flag_Wins_Over_Env()
    {
        var (opts, err) = CliOptions.Parse(["--web-token", "flagtok"], Usage,
            getEnv: k => k == "IDNET_WEB_TOKEN" ? "envtok" : null);
        Assert.Null(err);
        Assert.Equal("flagtok", opts!.WebToken);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Env_Used_When_No_Flag_And_Value_Is_Trimmed()
    {
        var (opts, err) = CliOptions.Parse([], Usage,
            getEnv: k => k == "IDNET_WEB_TOKEN" ? "  envtok  " : null);
        Assert.Null(err);
        Assert.Equal("envtok", opts!.WebToken); // trimmed — exactly what a flag-supplied token would be
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unset_Env_Leaves_Token_Null_For_Auto_Generate()
    {
        var (opts, err) = CliOptions.Parse([], Usage, getEnv: _ => null);
        Assert.Null(err);
        Assert.Null(opts!.WebToken); // ClientHost's auto-generate + TokenFile path stays reachable
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Blank_Env_Reads_As_Unset()
    {
        var (opts, err) = CliOptions.Parse([], Usage, getEnv: _ => "   ");
        Assert.Null(err);
        Assert.Null(opts!.WebToken); // whitespace-only EnvironmentFile value must not pin an empty token
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flag_Marks_Argv_Origin_And_Only_It_Earns_The_Warn()
    {
        var (flag, _) = CliOptions.Parse(["--web-token", "flagtok"], Usage, getEnv: _ => null);
        Assert.True(flag!.WebTokenFromArgs); // #211: the flag channel is exactly the ps/proc-visible one
        var warn = ClientHost.WebTokenArgvWarning(true);
        Assert.NotNull(warn);
        Assert.DoesNotContain("flagtok", warn!); // value-free by construction: the Warn cannot echo what argv carried

        var (env, _) = CliOptions.Parse([], Usage, getEnv: k => k == "IDNET_WEB_TOKEN" ? "envtok" : null);
        Assert.False(env!.WebTokenFromArgs); // env supply is not argv — it must not Warn
        Assert.Null(ClientHost.WebTokenArgvWarning(false));
    }
}
