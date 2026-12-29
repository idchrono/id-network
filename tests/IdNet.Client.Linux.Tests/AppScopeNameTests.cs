using IdNet.Client.Linux;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 7: systemd unit (cgroup dir) name → desktop-id. Names follow the systemd XDG
/// desktop-app convention and the forms recorded in the plan's spike findings (6: <c>systemd-run --user --scope
/// --unit=app-idnet-…</c> keeps the name verbatim, only invalid chars escaped; <c>systemd-escape</c> turns dashes into <c>\x2d</c>).</summary>
public sealed class AppScopeNameTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    // GNOME (gnome-shell launches every app into its own scope; dashes in the id escaped)
    [InlineData(@"app-gnome-firefox-12345.scope", "firefox")]
    [InlineData(@"app-gnome-org.gnome.Terminal-4242.scope", "org.gnome.Terminal")]
    [InlineData(@"app-gnome-gnome\x2dsystem\x2dmonitor-777.scope", "gnome-system-monitor")]
    // KDE (no launcher or "kde"; scope and @service forms)
    [InlineData(@"app-org.kde.konsole-1a2b3c.scope", "org.kde.konsole")]
    [InlineData(@"app-kde-org.kde.kate-99.scope", "org.kde.kate")]
    [InlineData(@"app-org.kde.dolphin@a1b2c3d4.service", "org.kde.dolphin")]
    [InlineData(@"app-kde-org.kde.okular@0.service", "org.kde.okular")]
    [InlineData(@"app-gnome-org.gnome.Evince.service", "org.gnome.Evince")] // the @<RANDOM> part is optional for services
    // Flatpak
    [InlineData(@"app-flatpak-org.mozilla.firefox-5555.scope", "org.mozilla.firefox")]
    [InlineData(@"app-flatpak-com.visualstudio.code-12.scope", "com.visualstudio.code")]
    // Snap → <snap>_<app>, the id of the .desktop file snapd exports
    [InlineData(@"snap.firefox.firefox-0b6a1d8e-4f6c-4c2b-9f1e-2a3b4c5d6e7f.scope", "firefox_firefox")]
    [InlineData(@"snap.telegram-desktop.telegram-desktop-0b6a1d8e-4f6c-4c2b-9f1e-2a3b4c5d6e7f.scope", "telegram-desktop_telegram-desktop")]
    [InlineData(@"snap.code.code.0b6a1d8e-4f6c-4c2b-9f1e-2a3b4c5d6e7f.scope", "code_code")] // older snapd: ".<uuid>"
    // our own run helper (spike finding 6: systemd-escape'd id + random suffix)
    [InlineData(@"app-idnet-org.mozilla.firefox-1234.scope", "org.mozilla.firefox")]
    [InlineData(@"app-idnet-my\x2dapp-8f3a.scope", "my-app")]
    [InlineData(@"app-idnet-my\x2eapp\x2dx-1.scope", "my.app-x")]
    [InlineData(@"app-idnet-caf\xc3\xa9-1.scope", "café")] // multi-byte UTF-8 escapes decode together
    // a foreign launcher that left raw dashes: only the last "-<suffix>" is stripped, the rest is taken as-is
    [InlineData(@"app-gnome-my-app-1234.scope", "my-app")]
    [InlineData(@"app-org.example.Tool-run-77.scope", "org.example.Tool-run")]
    public void Parses_App_Units(string unit, string expected) => Assert.Equal(expected, AppScopeName.TryParse(unit));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(@"session-2.scope")]
    [InlineData(@"init.scope")]
    [InlineData(@"dbus.service")]
    [InlineData(@"user@1000.service")]
    [InlineData(@"app.slice")]
    [InlineData(@"app-gnome-x.slice")]
    [InlineData(@"app-org.gnome.Terminal.slice")]
    [InlineData(@"run-r0123456789abcdef.scope")] // systemd-run without --unit: not recognisable
    [InlineData(@"vte-spawn-0b6a1d8e-4f6c-4c2b-9f1e-2a3b4c5d6e7f.scope")]
    [InlineData(@"app-gnome-1234.scope")] // launcher + suffix, no id
    [InlineData(@"app-firefox.scope")] // a scope without the random suffix
    [InlineData(@"app-.scope")]
    [InlineData(@"app-gnome-firefox-.scope")]
    [InlineData(@"app-org.kde.dolphin@.service")]
    [InlineData(@"app-@x.service")]
    [InlineData(@"app-gnome-firefox-1234.mount")]
    [InlineData(@"snap.firefox.hook.configure-0b6a1d8e-4f6c-4c2b-9f1e-2a3b4c5d6e7f.scope")] // snap hooks are not apps
    [InlineData(@"snap.firefox.firefox-1234.scope")] // snapd always uses a uuid
    [InlineData(@"app-idnet-bad\x0aid-1.scope")] // an escaped control char never becomes an id
    [InlineData(@"")]
    [InlineData(null)]
    public void Rejects_Non_App_Units(string? unit) => Assert.Null(AppScopeName.TryParse(unit));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Backslash_Without_Two_Hex_Digits_Is_Kept_Literally() =>
        Assert.Equal(@"a\xzb", AppScopeName.TryParse(@"app-idnet-a\xzb-1.scope"));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("firefox", new[] { "firefox" }, true)]
    [InlineData("firefox", new[] { "firefox.desktop" }, true)] // stripped on the allowlist side
    [InlineData("firefox.desktop", new[] { "firefox" }, true)] // … and on the parsed side
    [InlineData("org.telegram.desktop", new[] { "org.telegram.desktop" }, true)] // an id that legitimately ends in ".desktop"
    [InlineData("org.telegram.desktop", new[] { "org.telegram.desktop.desktop" }, true)]
    [InlineData("firefox", new[] { " firefox " }, true)]
    [InlineData("firefox", new[] { "Firefox" }, false)] // desktop-ids are case-sensitive
    [InlineData("firefox", new[] { "firefox-esr", "" }, false)]
    [InlineData("firefox", new string[0], false)]
    public void IsAllowed_Strips_An_Optional_Desktop_Suffix_On_Either_Side(string id, string[] allowed, bool expected) =>
        Assert.Equal(expected, AppScopeName.IsAllowed(id, allowed));
}
