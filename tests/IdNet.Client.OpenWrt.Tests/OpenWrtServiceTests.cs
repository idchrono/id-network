using IdNet.Client.OpenWrt;
using Xunit;

namespace IdNet.Tests;

/// <summary>The procd init + UCI lifecycle renderers (spec #380, Approach §4): pure text, pinned here. UCI owns ONLY the
/// lifecycle (enabled/web_host/join) — never the profile/transport/rules; the init reads the options at start, extracts
/// the single-file bundle to FLASH (not tmpfs), passes a first-boot join once, and its stop hook keeps the leak guard
/// (#319 — a restart must not fail-open).</summary>
public class OpenWrtServiceTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Procd_Init_Reads_Uci_Extracts_To_Flash_And_Keeps_The_Guard_On_Stop()
    {
        var init = OpenWrtService.RenderProcdInit("/usr/bin/idnet-client-openwrt", 8788);

        Assert.StartsWith("#!/bin/sh /etc/rc.common", init, StringComparison.Ordinal);
        Assert.Contains("USE_PROCD=1", init, StringComparison.Ordinal);
        Assert.Contains("PROG='/usr/bin/idnet-client-openwrt'", init, StringComparison.Ordinal);
        Assert.Contains("BUNDLE_DIR='/opt/idnet/.bundle'", init, StringComparison.Ordinal);
        Assert.Contains("config_load idnet", init, StringComparison.Ordinal);
        Assert.Contains("config_get_bool enabled main enabled 0", init, StringComparison.Ordinal);
        Assert.Contains("[ \"$enabled\" = 1 ] || return 0", init, StringComparison.Ordinal);
        Assert.Contains("procd_set_param env DOTNET_BUNDLE_EXTRACT_BASE_DIR \"$BUNDLE_DIR\"", init, StringComparison.Ordinal);
        Assert.Contains("procd_append_param command --web 8788", init, StringComparison.Ordinal);
        Assert.Contains("procd_append_param command --web-host \"$web_host\"", init, StringComparison.Ordinal);
        Assert.Contains("procd_append_param command --config \"$join\"", init, StringComparison.Ordinal);
        Assert.Contains("cleanup-routing --keep-leak-guard", init, StringComparison.Ordinal);
        Assert.Contains("procd_set_param respawn", init, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Procd_Init_With_Web_Off_Disables_The_Ui()
    {
        var init = OpenWrtService.RenderProcdInit("/usr/bin/idnet-client-openwrt", null);
        Assert.Contains("procd_append_param command --web off", init, StringComparison.Ordinal);
        Assert.DoesNotContain("--web 8788", init, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Uci_Config_Carries_Only_The_Lifecycle_Options()
    {
        var uci = OpenWrtService.RenderUciConfig(enabled: true, "192.168.1.1", "https://srv/join/tok");
        Assert.Equal(
            "config idnet 'main'\n" +
            "    option enabled '1'\n" +
            "    option web_host '192.168.1.1'\n" +
            "    option join 'https://srv/join/tok'\n",
            uci);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Uci_Config_Defaults_Are_Disabled_Empty_Host_And_No_Join()
    {
        var uci = OpenWrtService.RenderUciConfig(enabled: false, null, null);
        Assert.Equal(
            "config idnet 'main'\n" +
            "    option enabled '0'\n" +
            "    option web_host ''\n" +
            "    option join ''\n",
            uci);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Uci_Config_Escapes_Single_Quotes_In_Values()
    {
        // An embedded quote becomes the '\'' splice (the ShQuote escaping) — it can neither close the value nor
        // inject a statement; normal inputs stay byte-identical (the two pins above).
        var join = OpenWrtService.RenderUciConfig(enabled: true, "192.168.1.1", "https://srv/join/it's-a-token");
        Assert.Contains("option join 'https://srv/join/it'\\''s-a-token'", join, StringComparison.Ordinal);

        var host = OpenWrtService.RenderUciConfig(enabled: true, "host'quote", null);
        Assert.Contains("option web_host 'host'\\''quote'", host, StringComparison.Ordinal);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("192.168.1.1\noption injected 'x")]
    [InlineData("192.168.1.1\rfoo")]
    public void Uci_Config_Rejects_Newlines_In_Values(string value)
    {
        // A UCI value is one line — a smuggled newline would start a new config statement, so it is refused.
        Assert.Throws<ArgumentException>(() => OpenWrtService.RenderUciConfig(enabled: true, value, null));
        Assert.Throws<ArgumentException>(() => OpenWrtService.RenderUciConfig(enabled: true, null, value));
    }
}
