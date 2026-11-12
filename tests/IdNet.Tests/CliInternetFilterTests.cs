using IdNet.Client.Cli;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161: the one-shot <c>internet-filter</c> CLI over the routing file — mode set + round-trip,
/// auto-classifying <c>add</c>, per-entry validation that refuses without touching the file, exact-text <c>remove</c> from the
/// right list, and the inert note when domain rules exist but system DNS observes no names. A running instance picks the file
/// up through its watcher — the success lines say so; these tests re-open the store to prove what actually landed.</summary>
[Collection("engine-session")] // captures Console — serialized with the other CLI/engine suites like CliHelpTests
public sealed class CliInternetFilterTests : IDisposable
{
    private const string Binary = "idnet-client-test";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-cli-filter-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    private string TempPath() => Path.Combine(_dir, $"routing-{Guid.NewGuid():N}.json");

    [Fact]
    public void Mode_Sets_Roundtrips_Through_The_File_And_Off_Clears()
    {
        var path = TempPath();
        var (outp, _, code) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "whitelist"], Binary, path));
        Assert.Equal(0, code);
        Assert.Contains("whitelist", outp);
        Assert.Contains("no reconnect", outp);
        using (var check = new RoutingSettings(path))
        {
            Assert.Equal(InternetFilterMode.Whitelist, check.InternetFilterState.Mode);
        }

        // seed lists, then off clears the whole block (the lists ride the block):
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "^mail\\."], Binary, path));
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "off"], Binary, path));
        using var after = new RoutingSettings(path);
        Assert.Equal(InternetFilterMode.Off, after.InternetFilterState.Mode);
        Assert.Empty(after.InternetFilterState.Domains);

        // and a garbage mode never reaches the store:
        var (_, err, badCode) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "sideways"], Binary, path));
        Assert.Equal(2, badCode);
        Assert.Contains("mode all|whitelist|blacklist|off", err);
    }

    [Fact]
    public void Add_Classifies_Cidrs_And_Regexes_And_List_Prints_Both()
    {
        var path = TempPath();
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "blacklist"], Binary, path));
        Assert.Equal(0, RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "203.0.113.7/24"], Binary, path)).Code);
        Assert.Equal(0, RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", @"^bad\."], Binary, path)).Code);

        using (var check = new RoutingSettings(path))
        {
            Assert.Equal(["^bad\\."], check.InternetFilterState.Domains.ToArray()); // dot-pattern: a regex
            Assert.Equal(["203.0.113.0/24"], check.InternetFilterState.Cidrs.ToArray()); // dotted quad + /p: canonical CIDR
        }

        var (outp, _, code) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "list"], Binary, path));
        Assert.Equal(0, code);
        Assert.Contains("internet filter: blacklist", outp);
        Assert.Contains("domains: 1 · cidrs: 1", outp);
        Assert.Contains(@"^bad\.", outp);
        Assert.Contains("203.0.113.0/24", outp);

        // a broken range is CIDR intent, not a sneaky valid regex — the store's CIDR error names it…
        var (_, cidrErr, cidrCode) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "1.2.3.0/33"], Binary, path));
        Assert.Equal(1, cidrCode);
        Assert.Contains("cidr #2:", cidrErr);
        // …and a duplicate refuses instead of silently re-adding the equivalent range.
        var (_, dupErr, dupCode) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "203.0.113.9/24"], Binary, path));
        Assert.Equal(1, dupCode);
        Assert.Contains("already in the filter", dupErr);
    }

    [Fact]
    public void Add_Bad_Entry_Exits_NonZero_And_Leaves_The_File_Unchanged()
    {
        var path = TempPath();
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "whitelist"], Binary, path));
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "8.8.8.8/32"], Binary, path));
        var (before, _, _) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "list"], Binary, path));

        var (_, badRegex, regexCode) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "("], Binary, path));
        Assert.Equal(1, regexCode);
        Assert.Contains("domain #1:", badRegex); // the store's per-entry wording, 1-based — the list was empty, so the bad regex is entry #1

        var (again, _, _) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "list"], Binary, path));
        Assert.Equal(before, again); // nothing changed — a refused add saves nothing
    }

    [Fact]
    public void Remove_Deletes_From_The_Right_List_And_Unknown_Entries_Error()
    {
        var path = TempPath();
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "mode", "blacklist"], Binary, path));
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", @"^bad\."], Binary, path));
        RunCli(() => InternetFilterCommand.Run(["internet-filter", "add", "198.51.100.0/24"], Binary, path));

        Assert.Equal(0, RunCli(() => InternetFilterCommand.Run(["internet-filter", "remove", @"^bad\."], Binary, path)).Code);
        Assert.Equal(0, RunCli(() => InternetFilterCommand.Run(["internet-filter", "remove", "198.51.100.7/24"], Binary, path)).Code); // equivalent form finds the canonical entry

        using var check = new RoutingSettings(path);
        Assert.Empty(check.InternetFilterState.Domains);
        Assert.Empty(check.InternetFilterState.Cidrs);
        Assert.Equal(InternetFilterMode.Blacklist, check.InternetFilterState.Mode); // remove touches entries, never the mode

        var (_, err, code) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "remove", "nope"], Binary, path));
        Assert.Equal(1, code);
        Assert.Contains("no filter entry 'nope'", err);
    }

    [Fact]
    public void List_Notes_Inert_Domains_Under_System_Dns_Only()
    {
        var path = TempPath();
        using (var seed = new RoutingSettings(path))
        {
            Assert.Null(seed.SetDns("system", null));
            Assert.Null(seed.SetInternetFilter("whitelist", ["^mail\\."], null));
        }

        var (sysOut, _, sysCode) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "list"], Binary, path));
        Assert.Equal(0, sysCode);
        Assert.Contains("domain rules are inert", sysOut);
        Assert.Contains("IP/CIDR rules still apply", sysOut);

        using (var seed = new RoutingSettings(path))
        {
            Assert.Null(seed.SetDns("dns-forwarding", null)); // observation runs — the note is gone
        }

        var (fwdOut, _, _) = RunCli(() => InternetFilterCommand.Run(["internet-filter", "list"], Binary, path));
        Assert.DoesNotContain("inert", fwdOut);
    }

    // ---- the CLI under test: Console captured (the CliHelpTests discipline) ---------------------------------------

    private static (string Out, string Error, int Code) RunCli(Func<int> run)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = run(); // must complete before the writers are read — a tuple evaluates its elements in order
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }
}
