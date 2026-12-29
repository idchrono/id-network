using System.Text;
using System.Text.RegularExpressions;

namespace IdNet.Tests;

/// <summary>Spec #627 steps 4/5: the regression guard over test meaningfulness — every test body must actually
/// assert something: an <c>Assert.</c> call, a <c>Should</c> assertion, or a <c>.Throws</c> expectation (a bare
/// <c>Record.Exception</c> with no assertion on its result does not count — the rubric's "no-real-assertion"
/// category). A test that asserts through a named helper instead carries a justification comment
/// (<c>// meaningfulness: …</c>) on its attribute or signature line. The rubric's judgment categories (tautology,
/// tests-mocks-not-product, redundant coverage) stay agent-assisted — this guard pins the mechanical one, so a
/// test-for-the-sake-of-a-test cannot slip back in. Scans the test sources the way <see cref="TimingGuardTests"/>
/// does; the planted violations below pin that the guard actually catches the defect shapes (issue #627 AC).</summary>
public sealed class TestMeaningfulnessGuardTests
{
    /// <summary>The justification phrase a zero-assertion test must carry (on its attribute or signature line) to
    /// count as asserting through a named helper.</summary>
    internal const string JustificationMarker = "meaningfulness:";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Test_Sources_Have_No_Assertion_Free_Test_Bodies()
    {
        var root = TestSourceScanner.RepositoryRoot();
        var violations = new List<string>();
        foreach (var file in TestSourceScanner.EnumerateTestSources())
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            violations.AddRange(FindViolations(relative, File.ReadAllText(file)));
        }

        Assert.True(violations.Count == 0,
            "test sources carry an assertion-free test body — make it assert, or document the asserting helper with a \"" + JustificationMarker + " …\" comment on the attribute or signature line:\n" + string.Join("\n", violations));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Fails_On_A_Planted_Assertion_Free_Test()
    {
        // The exact defect shape the guard exists for (issue #627 AC: "a planted assertion-free test makes the
        // guard fail"), assembled at runtime so this file's own source stays clean.
        var planted = "[" + "Fact]\npublic void Test()\n{\n    RunSomething();\n}\n";

        var violations = FindViolations("Planted.cs", planted);
        var violation = Assert.Single(violations);
        Assert.Contains("no assertion", violation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Allows_A_Justified_Helper_Asserting_Test_And_A_Normal_Test()
    {
        // A zero-assertion body carrying the justification marker asserts through a named helper…
        var justified = "[" + "Fact]\npublic void Test() // " + JustificationMarker + " asserts through RunSomething\n{\n    RunSomething();\n}\n";
        Assert.Empty(FindViolations("Planted.cs", justified));

        // …and a body with a real assertion needs no comment.
        var asserting = "[" + "Fact]\npublic void Test()\n{\n    " + "Assert." + "True(RunSomething());\n}\n";
        Assert.Empty(FindViolations("Planted.cs", asserting));
    }

    /// <summary>The scan itself, over one file's source — the planted-violation tests above pin it without
    /// touching the tree. For every <c>[Fact]</c>/<c>[Theory]</c>: the method signature that follows the attribute
    /// stack, then its body (expression or block — the opening brace may sit on the signature line or, in this
    /// repo's Allman style, the lines after it). A body without an assertion token is a violation unless an
    /// attribute or signature line carries the <see cref="JustificationMarker"/>.</summary>
    internal static List<string> FindViolations(string fileName, string source)
    {
        var violations = new List<string>();
        // One walk: comments off AND string/char contents blanked (interpolation holes parsed through) — the
        // body's braces and assertion tokens are then code-only, so an interpolated JSON fixture's {, a string's
        // "Assert." text or a comment's apostrophe cannot skew the scan.
        var code = TestSourceScanner.StripCommentsAndStrings(source);
        var rawLines = source.Replace("\r\n", "\n").Split('\n');
        var codeLines = code.Replace("\r\n", "\n").Split('\n');
        var attributePattern = new Regex(@"^\s*\[(Fact|Theory)\b", RegexOptions.CultureInvariant);
        var assertionPattern = new Regex(@"Assert\.|\bShould\b|\.Throws", RegexOptions.CultureInvariant);

        for (int i = 0; i < codeLines.Length; i++)
        {
            if (!attributePattern.IsMatch(codeLines[i]))
            {
                continue;
            }

            // Skip the rest of the attribute stack ([Theory] + [InlineData…]…) and any blank lines; the first
            // real line after them is the test method's signature.
            int signature = i;
            while (signature + 1 < codeLines.Length)
            {
                var next = codeLines[signature + 1].Trim();
                if (next.Length > 0 && !next.StartsWith("[", StringComparison.Ordinal))
                {
                    break;
                }

                signature++;
            }

            if (signature + 1 >= codeLines.Length)
            {
                continue; // an attribute with no method after it — not a test shape this guard judges
            }

            int attributeLine = i;
            var body = ExtractBody(codeLines, signature + 1, out int lastLine);
            if (body.Length == 0)
            {
                continue; // no body shape recognized — the guard stays out of the way
            }

            i = lastLine; // the body is consumed — its lines are not attributes of another test

            if (assertionPattern.IsMatch(body))
            {
                continue;
            }

            // No assertion in the body: whitelist only via an explicit justification on the attribute or the
            // signature line (a test that asserts through a named helper).
            bool justified = false;
            for (int j = attributeLine; j <= signature + 1 && j < rawLines.Length; j++)
            {
                if (TestSourceScanner.CommentOf(rawLines[j]).Contains(JustificationMarker, StringComparison.OrdinalIgnoreCase))
                {
                    justified = true;
                    break;
                }
            }

            if (!justified)
            {
                violations.Add($"{fileName}:{signature + 2}: test body has no assertion — make it assert, or document the asserting helper with a \"{JustificationMarker} …\" comment");
            }
        }

        return violations;
    }

    /// <summary>The test method's body text, from the signature line at <paramref name="start"/>: the body starts
    /// on the signature line, or — a bare signature with the arrow/brace on the next line — on the first line after
    /// it that carries one. An expression body (<c>=&gt;</c>) runs to its terminating <c>;</c> (which may span
    /// lines); a block body runs from its opening brace to the matching close.
    /// <paramref name="lastLine"/> receives the index of the last line the body consumed.</summary>
    private static string ExtractBody(string[] codeLines, int start, out int lastLine)
    {
        lastLine = start;
        var first = codeLines[start];
        if (!first.Contains("=>") && !first.Contains('{'))
        {
            // Allman-style or split expression: the body's opening sits on a line after the bare signature.
            int scan = start + 1;
            while (scan < codeLines.Length && !codeLines[scan].Contains("=>") && !codeLines[scan].Contains('{'))
            {
                lastLine = scan;
                scan++;
            }

            if (scan >= codeLines.Length)
            {
                return string.Empty;
            }

            first = codeLines[scan];
            start = scan;
        }

        var arrow = first.IndexOf("=>", StringComparison.Ordinal);
        var brace = first.IndexOf('{');
        if (arrow >= 0 && (brace < 0 || arrow < brace))
        {
            // Expression body — the => precedes any { on the line (an object/collection initializer's { belongs
            // to the expression, not to a block). Runs to its terminating ; at paren/brace depth 0.
            var expression = new StringBuilder();
            var depth = 0;
            var exprBraces = 0;
            for (int i = start; i < codeLines.Length; i++)
            {
                var segment = i == start ? first[(arrow + 2)..] : codeLines[i];
                expression.Append(segment).Append('\n');
                lastLine = i;
                depth += segment.Count('(') - segment.Count(')');
                exprBraces += segment.Count('{') - segment.Count('}');
                if (depth <= 0 && exprBraces <= 0 && segment.Contains(';'))
                {
                    break;
                }
            }

            return expression.ToString();
        }

        int braceLine = start;
        while (braceLine < codeLines.Length && !codeLines[braceLine].Contains('{'))
        {
            lastLine = braceLine;
            braceLine++;
        }

        if (braceLine >= codeLines.Length)
        {
            return string.Empty;
        }

        var block = new StringBuilder();
        var braceDepth = 0;
        for (int i = braceLine; i < codeLines.Length; i++)
        {
            var segment = i == braceLine ? codeLines[i][codeLines[i].IndexOf('{')..] : codeLines[i];
            block.Append(segment).Append('\n');
            lastLine = i;
            braceDepth += segment.Count('{') - segment.Count('}');
            if (braceDepth <= 0)
            {
                break;
            }
        }

        return block.ToString();
    }
}
