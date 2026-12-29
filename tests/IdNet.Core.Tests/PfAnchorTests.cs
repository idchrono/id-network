using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Issue #254: the shared runtime pf anchor — the exact argv, the naming/order under Apple's wildcard, and the
/// load-then-verify contract driven off-host with a scripted runner (no pfctl, no real /etc/pf.conf). The load path must
/// never validate with <c>-n -f</c> and never touch the host's config file.</summary>
public class PfAnchorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-anchor-" + Guid.NewGuid().ToString("N"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Args_AreTheExactPfctlForms()
    {
        Assert.Equal($"-a {PfAnchor.GuardName} -f /tmp/rules.conf", PfAnchor.LoadArgs(PfAnchor.GuardName, "/tmp/rules.conf"));
        Assert.Equal($"-a {PfAnchor.GuardName} -s rules", PfAnchor.ShowRulesArgs(PfAnchor.GuardName));
        Assert.Equal($"-a {PfAnchor.GuardName} -s nat", PfAnchor.ShowNatArgs(PfAnchor.GuardName));
        Assert.Equal($"-a {PfAnchor.GuardName} -F all", PfAnchor.FlushArgs(PfAnchor.GuardName));

        // The sibling anchors task 02 loads are the same forms, addressed by their own names.
        Assert.Equal($"-a {PfAnchor.DnsName} -s nat", PfAnchor.ShowNatArgs(PfAnchor.DnsName));
        Assert.Equal($"-a {PfAnchor.NatName} -F all", PfAnchor.FlushArgs(PfAnchor.NatName));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Names_AreDistinctChildrenOfApplesWildcard_AndTheGuardSortsFirst()
    {
        var names = new[] { PfAnchor.GuardName, PfAnchor.DnsName, PfAnchor.NatName };
        Assert.Equal(3, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(names, name => Assert.StartsWith("com.apple/000.", name, StringComparison.Ordinal)); // children of the stock anchor "com.apple/*", before Apple's 0xx/2xx children
        Assert.True(string.CompareOrdinal(PfAnchor.GuardName, PfAnchor.DnsName) < 0, "the guard must be evaluated before the DNS anchor");
        Assert.True(string.CompareOrdinal(PfAnchor.GuardName, PfAnchor.NatName) < 0, "the guard must be evaluated before the NAT anchor");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Apply_LoadsTheRulesVerbatim_ReadsBackBothSections_AndDeletesA0600TempFile()
    {
        var dir = Path.Combine(_dir, "cfg", "idnet"); // missing on purpose — Apply creates it
        var calls = new List<string>();
        var rules = "# idnet leak guard begin\nblock drop out quick all\n";
        string? loadFile = null;
        string? written = null;
        UnixFileMode? mode = null;

        PfAnchor.Apply(PfAnchor.GuardName, rules, ["block drop out quick"], dir,
            (command, args) =>
            {
                calls.Add($"{command} {args}");
                var file = FileFromLoad(args)!;
                loadFile = file;
                written = File.ReadAllText(file);
                if (!OperatingSystem.IsWindows())
                {
                    mode = File.GetUnixFileMode(file);
                }
            },
            (command, args) =>
            {
                calls.Add($"{command} {args}");
                return "block drop out quick all\n";
            });

        Assert.Equal(rules, written); // the rule block goes into the file verbatim (comments and tables included)
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode); // 0600, born that way
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir)); // 0700 config dir
        }

        Assert.NotNull(loadFile);
        Assert.Equal([
            $"pfctl {PfAnchor.LoadArgs(PfAnchor.GuardName, loadFile!)}",
            $"pfctl {PfAnchor.ShowRulesArgs(PfAnchor.GuardName)}",
            $"pfctl {PfAnchor.ShowNatArgs(PfAnchor.GuardName)}",
        ], calls); // exactly load, filter read-back, translation read-back
        Assert.False(File.Exists(loadFile), "the rule file is removed after the load");
        Assert.DoesNotContain(calls, call => call.Contains("-n -f", StringComparison.Ordinal) || call.Contains("-f /etc/pf.conf", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Apply_DeletesTheTempFile_WhenTheLoadThrows()
    {
        Directory.CreateDirectory(_dir);
        string? loadFile = null;

        Assert.Throws<Exception>(() => PfAnchor.Apply(PfAnchor.GuardName, "block drop out quick all\n", ["block drop out quick"], _dir,
            (command, args) =>
            {
                loadFile = FileFromLoad(args);
                throw new Exception("`pfctl -a ... -f` failed: rules out of order (scripted)");
            },
            (command, args) => "unreachable"));

        Assert.NotNull(loadFile);
        Assert.False(File.Exists(loadFile), "a failed load must not leave the rule file behind");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Apply_FlushesAndThrows_WhenARequiredSignatureIsMissing()
    {
        Directory.CreateDirectory(_dir);
        var calls = new List<string>();

        var thrown = Assert.Throws<InvalidOperationException>(() => PfAnchor.Apply(PfAnchor.GuardName, "block drop out quick all\n", ["block drop out quick", "on utun9"], _dir,
            (command, args) => calls.Add(args),
            (command, args) => args.Contains("-s rules", StringComparison.Ordinal) ? "block drop out quick all\n" : ""));

        Assert.Contains(PfAnchor.FlushArgs(PfAnchor.GuardName), calls); // an unverified anchor is flushed, not left half-loaded
        Assert.Equal(PfAnchor.FlushArgs(PfAnchor.GuardName), calls[^1]);
        Assert.Contains("not verified present", thrown.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir)); // …and the rule file is gone
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Verify_RequiresEverySignature_OrNothing()
    {
        const string observed = "pass out quick on utun5 keep state\nblock drop out quick all\n";
        Assert.True(PfAnchor.Verify(observed, ["block drop out quick", "on utun5"]));
        Assert.False(PfAnchor.Verify(observed, ["block drop out quick", "on utun9"])); // one missing fragment = not armed
        Assert.False(PfAnchor.Verify(observed, ["BLOCK DROP OUT QUICK"])); // ordinal, not case-folded
        Assert.False(PfAnchor.Verify("", ["block drop out quick"])); // an empty dump is never "present"
    }

    /// <summary>The rule-file path out of a load argv (<c>-a &lt;anchor&gt; -f &lt;file&gt;</c>), or null for the read-backs.</summary>
    private static string? FileFromLoad(string args)
    {
        var marker = " -f ";
        var at = args.IndexOf(marker, StringComparison.Ordinal);
        return at < 0 ? null : args[(at + marker.Length)..];
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
