using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #425's CI wiring contract: every pull request runs the hermetic <c>scripts/tests/*.test.sh</c>
/// harnesses, shellcheck at warning severity over every tracked shell script, and the PowerShell bootstrap harness;
/// the <c>verify</c> aggregator — the one check the repository ruleset requires — reads the result of every gate, the
/// script jobs included. Spec #621's test-split contract: the dotnet suite runs as a per-project matrix (one job per
/// test project, <c>fail-fast: false</c>), folded into the unchanged <c>verify</c> name, and the release gate runs the
/// whole solution's suite. Spec #426's release-tag contract: the trigger admits <c>v[0-9]*</c> tags only so the
/// tag-shape guard can refuse them visibly, the guard's regex accepts bare <c>YYYY.MM.DD.HHMM</c> stamps and nothing
/// else, and AGENTS.md states the format. Line-based reads of the workflow files, the pattern of
/// <see cref="GithubInstallTests"/>.</summary>
public class WorkflowContractTests
{
    /// <summary>The ten per-product test projects the CI matrix runs (spec #621) — kept here so the matrix pin and
    /// the project list cannot drift apart silently.</summary>
    private static readonly string[] MatrixProjects =
    [
        "IdNet.Core", "IdNet.Storage", "IdNet.Server", "IdNet.Client.Core", "IdNet.Client.Linux",
        "IdNet.Client.Mac", "IdNet.Client.Windows", "IdNet.Client.OpenWrt", "IdNet.Client.Droid", "IdNet.ReleaseManifest",
    ];

    /// <summary>The five matrix jobs whose restore graph walks IdNet.Client.Core's android TFM (the Android-workload
    /// step's exact membership, spec #621) — the client-stack projects; the Droid job deliberately references nothing
    /// Android-related and runs without the workload.</summary>
    private static readonly string[] AndroidWorkloadProjects =
    [
        "IdNet.Client.Core", "IdNet.Client.Linux", "IdNet.Client.Mac", "IdNet.Client.Windows", "IdNet.Client.OpenWrt",
    ];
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

    private static string[] ReadWorkflowLines(string name) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", name))
            .Replace("\r\n", "\n")
            .Split('\n');

    /// <summary>One job's block: the lines between its <c>  name:</c> line and the next job (or a dedent).</summary>
    private static string[] JobLines(string[] lines, string job)
    {
        var start = Array.FindIndex(lines, l => l == $"  {job}:");
        Assert.True(start >= 0, $"the workflow has no '{job}' job");
        var end = start + 1;
        while (end < lines.Length)
        {
            var line = lines[end];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break; // a top-level key: the jobs mapping ended
            }

            if (line.StartsWith("  ") && !line.StartsWith("   ") && line.TrimEnd().EndsWith(":"))
            {
                break; // the next job
            }

            end++;
        }

        return lines[(start + 1)..end];
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ci_verify_requires_the_script_tests_job()
    {
        var lines = ReadWorkflowLines("ci.yml");

        // verify — the one required check — lists the script gates in its needs...
        var verify = JobLines(lines, "verify");
        var needsLine = verify.First(l => l.TrimStart().StartsWith("needs:", StringComparison.Ordinal)).TrimStart();
        var gates = needsLine["needs:".Length..].Trim().Trim('[', ']').Split(',').Select(g => g.Trim()).ToArray();
        Assert.Contains("script-tests", gates, StringComparer.Ordinal);
        Assert.Contains("script-tests-windows", gates, StringComparer.Ordinal);

        // ...and its aggregator reads every gate's result — script-tests included — not just some of them: the needs
        // JSON feeds a jq filter that names every gate whose result is not success.
        Assert.Contains(verify, l => l.Contains("toJSON(needs)", StringComparison.Ordinal));
        Assert.Contains(verify, l => l.Contains(".value.result != \"success\"", StringComparison.Ordinal));

        // The script-tests job runs every scripts/tests/*.test.sh harness — through run-all.sh, which globs them —
        // and shellcheck over every tracked shell script at warning severity (#425).
        var scriptTests = JobLines(lines, "script-tests");
        Assert.Contains(scriptTests, l => l.Contains("bash scripts/tests/run-all.sh", StringComparison.Ordinal));
        var shellcheck = scriptTests.FirstOrDefault(
            l => l.TrimStart().StartsWith("run:", StringComparison.Ordinal) && l.Contains("shellcheck", StringComparison.Ordinal));
        Assert.NotNull(shellcheck);
        Assert.Contains("--severity=warning", shellcheck!, StringComparison.Ordinal);
        foreach (var scope in new[] { ".githooks/pre-commit", "install/*.sh", "scripts/*.sh", "scripts/tests/*.sh" })
        {
            Assert.Contains(scope, shellcheck!, StringComparison.Ordinal);
        }

        var runAll = File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", "tests", "run-all.sh"));
        Assert.Contains("scripts/tests/*.test.sh", runAll, StringComparison.Ordinal);

        // The PowerShell bootstrap harness runs in CI too — on the Windows gate, where pwsh is the platform.
        var scriptTestsWindows = JobLines(lines, "script-tests-windows");
        Assert.Contains(scriptTestsWindows, l => l.Contains("shell: pwsh", StringComparison.Ordinal));
        Assert.Contains(scriptTestsWindows, l => l.Contains("scripts/tests/github-install.test.ps1", StringComparison.Ordinal));
    }

    /// <summary>Spec #621: the dotnet suite runs as a per-project matrix — one job per test project, fail-fast false,
    /// folded into the verify name the ruleset matches. Pins the matrix shape so a future edit cannot silently drop a
    /// project, re-enable fail-fast, or rename the aggregator.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ci_dotnet_tests_run_the_per_project_matrix()
    {
        var lines = ReadWorkflowLines("ci.yml");
        var dotnetTests = JobLines(lines, "dotnet-tests");

        // fail-fast stays false: one red project must not hide the others' verdicts.
        Assert.Contains(dotnetTests, l => l.TrimStart().StartsWith("fail-fast:", StringComparison.Ordinal) && l.Contains("false", StringComparison.Ordinal));

        // The matrix lists exactly the ten per-product test projects — no more, no fewer, no stray names.
        var matrixStart = Array.FindIndex(dotnetTests, l => l.TrimStart() == "project:");
        Assert.True(matrixStart >= 0, "the dotnet-tests job has no matrix.project list");
        var projects = new List<string>();
        for (var i = matrixStart + 1; i < dotnetTests.Length; i++)
        {
            var line = dotnetTests[i];
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            if (!line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
            {
                break; // the list ended
            }

            projects.Add(line.Trim()[2..].Trim());
        }

        Assert.Equal(MatrixProjects.OrderBy(p => p, StringComparer.Ordinal), projects.OrderBy(p => p, StringComparer.Ordinal));

        // Each job runs its own project's test assembly — the per-project command, never the old single suite path.
        Assert.Contains(dotnetTests, l => l.Contains("dotnet test tests/${{ matrix.project }}.Tests -c Release", StringComparison.Ordinal));
        Assert.DoesNotContain(dotnetTests, l => l.Contains("tests/IdNet.Tests ", StringComparison.Ordinal));

        // The Android-workload step is conditional on the five client-stack projects (the restore graph walks
        // Client.Core's android TFM there); the Droid job and the no-Client.Core jobs run without it.
        var workloadIf = dotnetTests.FirstOrDefault(l => l.TrimStart().StartsWith("if:", StringComparison.Ordinal) && l.Contains("matrix.project", StringComparison.Ordinal));
        Assert.NotNull(workloadIf);
        foreach (var project in AndroidWorkloadProjects)
        {
            Assert.Contains(project, workloadIf!, StringComparison.Ordinal);
        }

        // The verify aggregator — the one required check, name unchanged (the ruleset matches it) — needs the matrix job.
        var verify = JobLines(lines, "verify");
        var needsLine = verify.First(l => l.TrimStart().StartsWith("needs:", StringComparison.Ordinal)).TrimStart();
        var gates = needsLine["needs:".Length..].Trim().Trim('[', ']').Split(',').Select(g => g.Trim()).ToArray();
        Assert.Contains("dotnet-tests", gates, StringComparer.Ordinal);
    }

    /// <summary>Spec #621: the release gate runs the whole solution's suite (the ten per-product projects) in one pass,
    /// replacing the old single tests/IdNet.Tests command.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Release_gate_runs_the_solution_suite()
    {
        var lines = ReadWorkflowLines("release.yml");
        Assert.Contains(lines, l => l.Contains("dotnet test IdNet.slnx -c Release", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("dotnet test tests/IdNet.Tests", StringComparison.Ordinal));
    }

    /// <summary>release.yml's <c>on.push.tags</c> list, read line by line: every item's quoted pattern.</summary>
    private static string[] ReleaseTagPatterns()
    {
        var lines = ReadWorkflowLines("release.yml");
        var tags = Array.FindIndex(lines, l => l == "    tags:");
        Assert.True(tags >= 0, "release.yml has no on.push.tags list");

        var patterns = new List<string>();
        for (var i = tags + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (line.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                continue; // a comment inside the list
            }

            if (!line.StartsWith("      - ", StringComparison.Ordinal))
            {
                break; // the list ended
            }

            // The pattern is the line's FIRST quoted token — a trailing comment may itself carry an apostrophe.
            var open = line.IndexOf('\'');
            Assert.True(open >= 0, $"the tags list item is not a quoted pattern: {line}");
            var close = line.IndexOf('\'', open + 1);
            Assert.True(close > open, $"the quoted pattern is not closed on one line: {line}");
            patterns.Add(line[(open + 1)..close]);
        }

        return patterns.ToArray();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Release_trigger_admits_v_tags_so_the_guard_can_refuse_them()
    {
        // Spec #426: a v-prefixed tag used to start no run at all, so the tag-shape guard's error never fired —
        // silence instead of a reason. The trigger now also matches v[0-9]*, admitted only so the guard below can
        // refuse such a tag with a red run; the bare pattern keeps publishing untouched.
        var patterns = ReleaseTagPatterns();
        Assert.Contains("[0-9]*", patterns, StringComparer.Ordinal);
        Assert.Contains("v[0-9]*", patterns, StringComparer.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Release_tag_guard_accepts_only_bare_stamps()
    {
        var lines = ReadWorkflowLines("release.yml");
        var guard = lines.FirstOrDefault(
            l => l.Contains("$GITHUB_REF_NAME", StringComparison.Ordinal) && l.Contains(" =~ ", StringComparison.Ordinal));
        Assert.NotNull(guard);

        // The regex is the text between '=~ ' and ' ]]' on the guard line — read from the workflow, never
        // duplicated here. The POSIX ERE used there ([0-9], {n}, \., anchors) means the same in .NET.
        var open = guard!.IndexOf(" =~ ", StringComparison.Ordinal) + " =~ ".Length;
        var close = guard.IndexOf(" ]]", StringComparison.Ordinal);
        Assert.True(close > open, $"the guard line carries no =~ <regex> ]]: {guard}");
        var guardRegex = new Regex(guard[open..close]);

        Assert.True(guardRegex.IsMatch("2026.12.21.1958"), "a bare YYYY.MM.DD.HHMM stamp must pass the guard");
        Assert.False(guardRegex.IsMatch("v2026.12.21.1958"), "a v-prefixed stamp must fail the guard — that is the point of #426");
        Assert.False(guardRegex.IsMatch("2026.12.21.195800"), "a five-digit minute block must fail the guard");
        Assert.False(guardRegex.IsMatch("2026.12.21"), "a date-only stamp must fail the guard");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Agents_md_states_the_release_tag_format()
    {
        var agents = File.ReadAllText(Path.Combine(RepositoryRoot(), "AGENTS.md"));
        Assert.Contains("# Releases", agents, StringComparison.Ordinal);
        Assert.Contains("YYYY.MM.DD.HHMM", agents, StringComparison.Ordinal);
    }
}
