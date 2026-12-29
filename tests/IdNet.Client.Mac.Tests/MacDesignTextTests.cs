namespace IdNet.Tests;

/// <summary>Spec #454 (macOS docs rewrite): the macOS client's help, its project file, its platform comments and the
/// pf leak-guard comments described the design #254 and #322 retired — pf rules written into /etc/pf.conf marker
/// blocks, DNS redirected by a pf rule, and an /etc/resolver file the client never writes. The current design: two
/// runtime anchors under the stock <c>anchor "com.apple/*"</c> (<c>com.apple/000.idnet</c> leak guard,
/// <c>com.apple/000.idnet-nat</c> exit-node NAT; /etc/pf.conf is never written) plus the active network service's DNS
/// servers pointed at the session resolver on loopback (MacDnsOverride). This guard pins the retired phrases out of
/// the six source files #454 touched — a future edit cannot quietly reintroduce the old design's wording.</summary>
public class MacDesignTextTests
{
    /// <summary>The six source files #454's Approach step 1 rewrote; each held at least one retired phrase on
    /// <c>f4a65376</c>, so the test fails on the pre-rewrite tree.</summary>
    private static readonly string[] SourceFiles =
    [
        Path.Combine("src", "IdNet.Client.Mac", "Program.cs"),
        Path.Combine("src", "IdNet.Client.Mac", "IdNet.Client.Mac.csproj"),
        Path.Combine("src", "IdNet.Client.Mac", "MacPlatform.cs"),
        Path.Combine("src", "IdNet.Client.Core", "Platform", "ILeakGuard.cs"),
        Path.Combine("src", "IdNet.Client.Core", "Diagnostics", "Checks", "LeakGuardCheck.cs"),
        Path.Combine("src", "IdNet.Core", "Net", "PfLeakGuard.cs"),
    ];

    /// <summary>The design phrases #254/#322 retired: pf marker blocks in /etc/pf.conf, /etc/resolver files and
    /// strip-first config rewrites. (The legacy-cleanup mentions in PfAnchor, PfNat, PfDnsRedirect, PfAppDirect and
    /// MacProbe are accurate today and out of #454's scope — this guard only reads the six files above.)</summary>
    private static readonly string[] RetiredPhrases =
    [
        "DNS redirection is a marker block",
        "marker block in /etc/pf.conf",
        "writes /etc/pf.conf",
        "/etc/pf.conf idnet blocks",
        "/etc/resolver for",
        "a pf config block",
        "the marker block + pf state",
        "strip-first rewrite",
        "'s marker pairs",
        "as written into the pf config",
    ];

    /// <summary>Acceptance criterion: none of the six macOS-design source files may carry a retired phrase — the
    /// help, the csproj comment and the code comments describe runtime anchors under <c>com.apple/*</c> and the DNS
    /// override, not /etc/pf.conf marker blocks or /etc/resolver files.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_Sources_Describe_Anchors_And_The_Dns_Override_Not_Pf_Conf()
    {
        var root = RepositoryRoot();
        foreach (var file in SourceFiles)
        {
            var source = File.ReadAllText(Path.Combine(root, file));
            foreach (var phrase in RetiredPhrases)
            {
                Assert.DoesNotContain(phrase, source);
            }
        }
    }

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IdNet.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
