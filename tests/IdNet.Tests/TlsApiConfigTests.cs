using IdNet.Core.Settings;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The built-in TLS configuration surface (spec #233 task 02) before any socket exists: the
/// flag &gt; env &gt; settings.json precedence of <c>--tls-domain</c> / <c>--tls-email</c> / <c>--tls-ca-staging</c>
/// (<see cref="TlsArg"/> in Program.cs, pinned directly like <c>StartupLogLevel</c>), the rules that make a boot refuse
/// (a <c>--tls-domain</c> flag with no contact email, without <c>--web</c>, or with a value that is not a hostname — all
/// exit-2 errors) versus warn-and-boot-off (the env pair or a half-saved card, which must never restart-loop an installed
/// unit), and the hostname/contact validators the CLI parse and <c>PUT /api/tls</c> share so the two can never disagree.
/// The remediation mapping (a refused bind names <c>install-service</c> / CAP_NET_BIND_SERVICE) rides along — it is the
/// other pure half of the feature the API renders.</summary>
public class TlsApiConfigTests
{
    private const string Domain = "vpn.example.com";
    private const string Email = "ops@example.com";

    // ---- precedence + rules --------------------------------------------------------------------

    [Fact]
    public void Nothing_Configured_Offers_No_TLS_And_Says_Nothing()
    {
        var (cfg, error) = Resolve();
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.False(cfg.Pinned);
        Assert.Null(cfg.Warning);
    }

    [Fact]
    public void The_Domain_Flag_Without_Any_Email_Is_A_Rejected_Option()
    {
        // spec AC: enabling TLS without a contact email never silently boots — the flag is operator intent, so it exits 2.
        var (cfg, error) = Resolve([TlsArg.DomainFlag, Domain]);
        Assert.NotNull(error);
        Assert.Contains($"{TlsArg.DomainFlag} needs a contact email", error);
        Assert.Contains(TlsArg.EmailFlag, error);   // the message names how to supply it, not just "bad option"
        Assert.Contains(TlsArg.EmailEnvVar, error);
        Assert.False(cfg.Requested);
        Assert.Null(cfg.Warning); // a rejected option is an error, never a warn-and-continue
    }

    [Fact]
    public void The_Domain_Flag_Without_Web_Is_A_Rejected_Option()
    {
        var (_, error) = Resolve([TlsArg.DomainFlag, Domain, TlsArg.EmailFlag, Email], webEnabled: false);
        Assert.NotNull(error);
        Assert.Contains("--web", error); // the built-in host serves the web ui, so it names the missing precondition
    }

    [Fact]
    public void The_Domain_Flag_Wins_Over_The_Env_And_Settings()
    {
        var (cfg, error) = Resolve([TlsArg.DomainFlag, "flag.example.com", TlsArg.EmailFlag, "flag@ops.example.com"],
            domainEnv: "env.example.com", emailEnv: "env@ops.example.com",
            enabledSetting: true, domainSetting: "stored.example.com", emailSetting: "stored@ops.example.com");
        Assert.Null(error);
        Assert.Equal(("flag.example.com", "flag@ops.example.com"), (cfg.Domain, cfg.Email));
        Assert.True(cfg.Requested);
        Assert.True(cfg.Pinned); // a flag-set domain is deploy configuration: the card renders read-only
    }

    [Fact]
    public void The_Env_Pair_Wins_Over_Settings_And_Pins_The_Card()
    {
        var (cfg, error) = Resolve(domainEnv: "env.example.com", emailEnv: "env@ops.example.com",
            enabledSetting: false, domainSetting: "stored.example.com", emailSetting: "stored@ops.example.com");
        Assert.Null(error);
        Assert.Equal(("env.example.com", "env@ops.example.com"), (cfg.Domain, cfg.Email));
        Assert.True(cfg.Requested);
        Assert.True(cfg.Pinned);
    }

    [Fact]
    public void The_Flag_Email_Wins_Over_The_Env_Email_Under_A_Flag_Domain()
    {
        var (cfg, error) = Resolve([TlsArg.DomainFlag, Domain, TlsArg.EmailFlag, Email], emailEnv: "env@ops.example.com");
        Assert.Null(error);
        Assert.Equal(Email, cfg.Email);
    }

    [Fact]
    public void A_Persisted_Card_Auto_EnablesWithout_Flag_Or_Env()
    {
        // What "enable it in the web ui" means for the next boot: the saved triple alone turns HTTPS on, unpinned.
        var (cfg, error) = Resolve(enabledSetting: true, domainSetting: Domain, emailSetting: Email);
        Assert.Null(error);
        Assert.True(cfg.Requested);
        Assert.Equal((Domain, Email), (cfg.Domain, cfg.Email));
        Assert.False(cfg.Pinned);
        Assert.Null(cfg.Warning);
    }

    [Fact]
    public void A_Persisted_Disable_Boots_Quiet_Off()
    {
        var (cfg, error) = Resolve(enabledSetting: false, domainSetting: Domain, emailSetting: Email);
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.Null(cfg.Warning); // the operator turned it off — nothing to complain about
        Assert.Equal((Domain, Email), (cfg.Domain, cfg.Email)); // the saved values survive the disable (the card refills)
    }

    [Fact]
    public void An_Env_Domain_Without_Email_Off_With_A_Named_Warning()
    {
        // A unit with a half-set env must keep serving instead of restart-looping — a Warn, not exit 2 (the IDNET_DL precedent).
        var (cfg, error) = Resolve(domainEnv: Domain);
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.NotNull(cfg.Warning);
        Assert.Contains(TlsArg.DomainEnvVar, cfg.Warning);
        Assert.Contains("email", cfg.Warning);
    }

    [Fact]
    public void An_Env_Domain_Without_Web_Off_With_A_Named_Warning()
    {
        var (cfg, error) = Resolve(domainEnv: Domain, emailEnv: Email, webEnabled: false);
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.Contains("--web", cfg.Warning);
    }

    [Theory]
    [InlineData(null, Email, "tlsDomain")]  // enabled + email but no domain
    [InlineData(Domain, null, "tlsEmail")]  // enabled + domain but no contact
    public void An_Enabled_Card_That_Is_Incomplete_Warns_And_Stays_Off(string? domain, string? email, string names)
    {
        // The saved card half-enabled (an operator who closed the dialog halfway): the boot must serve, not exit —
        // and the one Warn must name the setting the TLS card is still missing.
        var (cfg, error) = Resolve(enabledSetting: true, domainSetting: domain, emailSetting: email);
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.False(cfg.Pinned);
        Assert.NotNull(cfg.Warning);
        Assert.Contains(names, cfg.Warning);
    }

    [Fact]
    public void A_Garbage_Stored_Domain_Reads_As_Unset_Instead_Of_An_Error()
    {
        // SettingsStore's stance on values it cannot use: not fatal, just absent — the boot then warns about the incomplete card.
        var (cfg, error) = Resolve(enabledSetting: true, domainSetting: "https://vpn.example.com/", emailSetting: Email);
        Assert.Null(error);
        Assert.False(cfg.Requested);
        Assert.Contains(SettingsStore.TlsDomainKey, cfg.Warning);
    }

    [Theory]
    [InlineData(true, false, true)]   // --tls-ca-staging
    [InlineData(false, true, true)]   // IDNET_TLS_CA_STAGING
    [InlineData(false, false, false)] // production CA by default
    public void The_Staging_CA_Comes_From_Flag_Or_Env(bool flag, bool env, bool expected)
    {
        var args = flag ? new[] { TlsArg.StagingFlag } : [];
        var (cfg, _) = Resolve(args, domainEnv: Domain, emailEnv: Email, stagingEnv: env);
        Assert.Equal(expected, cfg.Staging);
    }

    [Fact]
    public void Staging_Is_Reported_Even_When_TLS_Is_Off()
    {
        // The service is built with the resolved CA on every boot (the card can turn TLS on later without a restart).
        var (cfg, _) = Resolve([TlsArg.StagingFlag]);
        Assert.True(cfg.Staging);
        Assert.False(cfg.Requested);
    }

    [Theory]
    [InlineData(new[] { TlsArg.DomainFlag }, "needs a DOMAIN argument")]
    [InlineData(new[] { TlsArg.DomainFlag, "https://vpn.example.com" }, "not a hostname")]
    [InlineData(new[] { TlsArg.DomainFlag, "vpn.example.com:8443" }, "not a hostname")]
    [InlineData(new[] { TlsArg.DomainFlag, "192.168.1.5" }, "not a hostname")]
    [InlineData(new[] { TlsArg.DomainFlag, "*.example.com" }, "not a hostname")]
    [InlineData(new[] { TlsArg.DomainFlag, Domain, TlsArg.EmailFlag }, "needs an EMAIL argument")]
    [InlineData(new[] { TlsArg.DomainFlag, TlsArg.EmailFlag, "ops@example.com" }, "needs a DOMAIN argument")] // a swallowed next flag reads as the missing value, not as a bizarre domain
    [InlineData(new[] { TlsArg.DomainFlag, Domain, TlsArg.EmailFlag, TlsArg.StagingFlag }, "needs an EMAIL argument")]
    [InlineData(new[] { TlsArg.DomainFlag, Domain, TlsArg.EmailFlag, "ops@example" }, "is not a contact address")]
    public void A_Malformed_Flag_Value_Is_An_Error_Naming_The_Option(string[] args, string fragment)
    {
        var (cfg, error) = Resolve(args, emailEnv: args.Contains(TlsArg.EmailFlag) ? null : Email);
        Assert.NotNull(error);
        Assert.Contains(fragment, error);
        Assert.False(cfg.Requested);
    }

    [Fact]
    public void A_Malformed_Env_Domain_Is_An_Error_Too()
    {
        // A deploy pin is an instruction: a typo that would mean "TLS off" must fail loudly (the IDNET_WEB_HOST rule).
        var (_, error) = Resolve(domainEnv: "vpn.example.com/login");
        Assert.NotNull(error);
        Assert.Contains(TlsArg.DomainEnvVar, error);
    }

    // ---- the shared validators (PUT /api/tls parses the same way) --------------------------------

    [Theory]
    [InlineData("vpn.example.com", "vpn.example.com")]
    [InlineData("  VPN.Example.COM  ", "vpn.example.com")]      // the card's value is stored normalized
    [InlineData("vpn.example.com.", "vpn.example.com")]         // a trailing root dot is the same host
    [InlineData("xn--80ak6aa92e.com", "xn--80ak6aa92e.com")]    // an ACE name is already the wire form
    [InlineData("фаил.example.com", "xn--80aqj7a.example.com")] // an IDN becomes the punycode the order + SAN carry
    [InlineData("a-b.example.co.uk", "a-b.example.co.uk")]
    public void A_Hostname_Normalizes(string raw, string expected) =>
        Assert.Equal(expected, TlsEndpoints.TryNormalizeDomain(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("example")]                    // one label: Let's Encrypt cannot validate it
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]                  // an IP gets no certificate
    [InlineData("::1")]
    [InlineData("http://vpn.example.com")]     // a pasted URL is the commonest mistake
    [InlineData("https://vpn.example.com/path")]
    [InlineData("vpn.example.com:8443")]
    [InlineData("vpn.example.com?x=1")]
    [InlineData("ops@example.com")]            // an email is not a host
    [InlineData("*.example.com")]              // wildcards are DNS-01 territory (out of scope)
    [InlineData("vpn..example.com")]
    [InlineData("vpn_example.com")]            // STD-3: an underscore is not a hostname label
    [InlineData("-vpn.example.com")]
    [InlineData("vpn.example.com\u0000evil")]
    public void A_Non_Hostname_Is_Refused(string? raw) => Assert.Null(TlsEndpoints.TryNormalizeDomain(raw));

    [Theory]
    [InlineData("ops@example.com", true)]
    [InlineData("  Ops@Example.COM ", true)]           // only whitespace / case are normalized away
    [InlineData("ops@vpn.example.co.uk", true)]
    [InlineData("", false)]
    [InlineData("ops", false)]                         // no @
    [InlineData("@example.com", false)]                // empty local part
    [InlineData("ops@", false)]
    [InlineData("ops@example", false)]                 // the domain half follows the hostname rule
    [InlineData("ops@exa mple.com", false)]            // no whitespace anywhere
    [InlineData("ops@ops@example.com", false)]         // exactly one @
    public void The_Contact_Check_Follows_One_Address_Shape(string raw, bool valid) =>
        Assert.Equal(valid, TlsEndpoints.IsContactEmail(raw));

    // ---- bind failure → the repair the operator can act on ----------------------------------------

    [Fact]
    public void A_Bind_Failure_Names_Install_Service_And_The_Capability()
    {
        // spec AC: the unprivileged `idnet` unit without CAP_NET_BIND_SERVICE must be told what to re-run — the pure half
        // of the mapping the card renders (a real EACCES bind needs privileges we do not have in a test).
        var error = new IdNet.Server.Tls.TlsState.Error(
            "cannot bind the public TLS host: Failed to bind to address https://0.0.0.0:443: permission denied.", "generic hint");
        var remediation = TlsEndpoints.Remediation(error);
        Assert.Contains("install-service", remediation);
        Assert.Contains("CAP_NET_BIND_SERVICE", remediation);
    }

    [Theory]
    [InlineData("cannot bind the public TLS host: Failed to bind to address http://0.0.0.0:80: address already in use.")]
    [InlineData("Failed to bind to address https://0.0.0.0:443: permission denied.")]
    [InlineData("Requested operation is not permitted")]
    public void Every_Bind_Shape_Maps_To_The_Repair(string message) =>
        Assert.Contains("install-service", TlsEndpoints.Remediation(new IdNet.Server.Tls.TlsState.Error(message, "generic hint")));

    [Fact]
    public void An_Access_Denied_Exception_Maps_But_A_Ca_Rejection_Does_Not()
    {
        Assert.Contains("CAP_NET_BIND_SERVICE",
            TlsEndpoints.Remediation(new UnauthorizedAccessException("permission denied : 443"), "fallback"));
        Assert.Contains("CAP_NET_BIND_SERVICE",
            TlsEndpoints.Remediation(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied), "fallback"));
        Assert.Equal("fallback", TlsEndpoints.Remediation(new InvalidOperationException("the directory vanished"), "fallback"));

        // A CA sentence keeps the service's own hint (the ufw / :80 reachability line), never the capability line.
        var error = new IdNet.Server.Tls.TlsState.Error("mock rejects: identifier policy", "check the dns + firewall");
        Assert.Equal("check the dns + firewall", TlsEndpoints.Remediation(error));
    }

    // ---- helper -----------------------------------------------------------------------------------

    private static (TlsArg.Config Config, string? Error) Resolve(
        string[]? args = null, string? domainEnv = null, string? emailEnv = null, bool stagingEnv = false, bool webEnabled = true,
        bool? enabledSetting = null, string? domainSetting = null, string? emailSetting = null)
        => TlsArg.Resolve(args ?? [], domainEnv, emailEnv, stagingEnv, webEnabled, enabledSetting, domainSetting, emailSetting);
}
