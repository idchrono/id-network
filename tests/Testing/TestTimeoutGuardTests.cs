using System.Text.RegularExpressions;

namespace IdNet.Tests;

/// <summary>Spec #627 step 4: the regression guard over the suite's per-test hard timeouts. Every
/// <c>[Fact]</c>/<c>[Theory]</c> in the test tree must carry <c>Timeout = TestTimeouts.DefaultMs</c> — or another
/// named <see cref="TestTimeouts"/> policy constant for a legitimately longer test; the ceiling is uniform by
/// design, so an ad-hoc literal (<c>Timeout = 5000</c>) is a violation too. xUnit v3's <c>Timeout</c> is the outer
/// hang net (#617's TimingBudget/Wait stays the inner outcome margin, and the two do not conflict): without it a
/// hung test stalls its CI job to the 30-minute cap instead of failing fast with a TestTimeoutException. Scans the
/// test sources the way <see cref="TimingGuardTests"/> does; the planted violations below pin that the guard
/// actually catches the defect shapes (issue #627 AC).</summary>
public sealed class TestTimeoutGuardTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Test_Sources_Carry_A_Policy_Timeout_On_Every_Fact_And_Theory()
    {
        var root = TestSourceScanner.RepositoryRoot();
        var violations = new List<string>();
        foreach (var file in TestSourceScanner.EnumerateTestSources())
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            violations.AddRange(FindViolations(relative, File.ReadAllText(file)));
        }

        Assert.True(violations.Count == 0,
            "test sources carry a [Fact]/[Theory] without the suite's policy timeout — stamp it Timeout = TestTimeouts.DefaultMs (a named TestTimeouts constant for a legitimately longer test, never an ad-hoc literal):\n" + string.Join("\n", violations));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Fails_On_A_Planted_Fact_Without_A_Timeout()
    {
        // The exact defect shape the guard exists for (issue #627 AC: "a planted [Fact] without a Timeout
        // argument makes the guard fail"), assembled at runtime so this file's own source stays clean.
        var planted = "[" + "Fact]\npublic void Test()\n{\n}\n";

        var violations = FindViolations("Planted.cs", planted);
        var violation = Assert.Single(violations);
        Assert.Contains("lacks a Timeout", violation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Fails_On_A_Planted_AdHoc_Timeout_Literal()
    {
        // A tuned-by-hand literal instead of the policy constant — the uniform ceiling is the point.
        var planted = "[" + "Fact(Timeout = 5000)]\npublic void Test()\n{\n}\n";

        var violations = FindViolations("Planted.cs", planted);
        var violation = Assert.Single(violations);
        Assert.Contains("policy constant", violation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Allows_A_Policy_Stamped_Fact_And_Theory()
    {
        // The stamped shape the migration produces — no violation, with or without a trailing comment.
        var fact = "[" + "Fact(Timeout = TestTimeouts.DefaultMs)]\npublic void Test()\n{\n}\n";
        var theory = "[" + "Theory(Timeout = TestTimeouts.DefaultMs)] // a justified theory\npublic void Test(int x)\n{\n}\n";
        Assert.Empty(FindViolations("Planted.cs", fact));
        Assert.Empty(FindViolations("Planted.cs", theory));
    }

    /// <summary>The scan itself, over one file's source — the planted-violation tests above pin it without
    /// touching the tree. A violation is a <c>[Fact]</c>/<c>[Theory]</c> whose attribute (consumed across lines,
    /// so a multi-line argument list is judged as one attribute) carries no <c>Timeout</c>, or one that is not a
    /// <see cref="TestTimeouts"/> policy constant.</summary>
    internal static List<string> FindViolations(string fileName, string source)
    {
        var violations = new List<string>();
        var code = TestSourceScanner.StripComments(source);
        var codeLines = code.Replace("\r\n", "\n").Split('\n');
        var attributePattern = new Regex(@"^\s*\[(Fact|Theory)\b", RegexOptions.CultureInvariant);

        for (int i = 0; i < codeLines.Length; i++)
        {
            var match = attributePattern.Match(codeLines[i]);
            if (!match.Success)
            {
                continue;
            }

            // The attribute's own text — consume following lines until it closes, so a multi-line [Fact(…)]
            // is judged as one attribute rather than as a headless one.
            var attribute = codeLines[i];
            while (!attribute.Contains(']') && i + 1 < codeLines.Length)
            {
                i++;
                attribute += " " + codeLines[i].Trim();
            }

            var what = match.Groups[1].Value;
            if (attribute.Contains("Timeout = TestTimeouts.", StringComparison.Ordinal))
            {
                continue; // the policy constant — DefaultMs today, a named one tomorrow
            }

            if (attribute.Contains("Timeout", StringComparison.Ordinal))
            {
                violations.Add($"{fileName}:{i + 1}: [{what}] carries an ad-hoc Timeout — use a TestTimeouts policy constant (Timeout = TestTimeouts.DefaultMs), never a literal");
            }
            else
            {
                violations.Add($"{fileName}:{i + 1}: [{what}] lacks a Timeout — stamp it Timeout = TestTimeouts.DefaultMs");
            }
        }

        return violations;
    }
}
