using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #425's CI wiring contract: every pull request runs the hermetic <c>scripts/tests/*.test.sh</c>
/// harnesses, shellcheck at warning severity over every tracked shell script, and the PowerShell bootstrap harness;
/// the <c>verify</c> aggregator — the one check the repository ruleset requires — reads the result of every gate, the
/// script jobs included. Line-based reads of the workflow files, the pattern of <see cref="GithubInstallTests"/>.</summary>
public class WorkflowContractTests
{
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

    [Fact]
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
}
