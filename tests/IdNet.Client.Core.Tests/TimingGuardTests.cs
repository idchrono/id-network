using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #617 step 6: the regression guard over the timing families' rebuild. It bans the two shapes that
/// produced the repo's load-induced flakes (#474/#554/#560/#589/#602/#604/#605): a fixed-budget
/// <c>Thread.Sleep</c>/<c>Task.Delay(&lt;literal&gt;)</c> sitting right before an assertion (the wait decides when
/// the test looks, not the outcome), and a literal budget inside a sampling loop (the hand-rolled WaitUntil shape
/// the ~28 private copies had). Budgets now come from <see cref="TimingBudget"/>; a <c>Task.Delay</c> that is a
/// documented margin beat — a justification comment carrying the phrase "margin beat" on the delay's own line or
/// the line above — is allowed. Scans the test sources the way <see cref="TestPortsGuardTests"/> does; the planted
/// violations below pin that the guard actually catches the defect shapes (issue #617 AC).</summary>
public sealed class TimingGuardTests
{
    /// <summary>The guard's own machinery and the policy/helper infrastructure that legitimately owns the sampling
    /// beat (<see cref="Wait"/>) and its budgets (<see cref="TimingBudget"/>) are not test bodies — they are out
    /// of the scan, like <see cref="TestPortsGuardTests"/>'s construction-helper exclusion.</summary>
    private static readonly string[] ExcludedFiles =
    [
        "TimingGuardTests.cs",
        "TestSourceScanner.cs",
        "Wait.cs",
        "TimingBudget.cs",
        "TimingBudgetTests.cs",
    ];

    /// <summary>The justification phrase a <c>Task.Delay</c> must carry to count as a documented margin beat.</summary>
    internal const string MarginBeatMarker = "margin beat";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Test_Sources_Carry_No_Magic_Budget_Before_An_Assertion_Or_In_A_Sampling_Loop()
    {
        var violations = new List<string>();
        foreach (var file in TestSourceScanner.EnumerateTestSources())
        {
            if (ExcludedFiles.Contains(TestSourceScanner.NameOf(file), StringComparer.Ordinal))
            {
                continue;
            }

            violations.AddRange(FindViolations(TestSourceScanner.NameOf(file), File.ReadAllText(file)));
        }

        Assert.True(violations.Count == 0,
            "test sources carry a fixed-budget delay before an assertion or inside a sampling loop — move the wait onto Wait/TimingBudget, or make the delay a documented margin beat (a justification comment carrying \"" + MarginBeatMarker + "\"):\n" + string.Join("\n", violations));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Fails_On_A_Planted_Sleep_Before_An_Assertion()
    {
        // The exact defect shape the guard exists for (issue #617 AC: "fails on a deliberately-planted
        // Thread.Sleep(500) before an assertion"), assembled at runtime so this file's own source stays clean.
        var planted = "public void Test()\n{\n    " + "Thread." + "Sleep(500);\n    " + "Assert." + "True(true);\n}\n";

        var violations = FindViolations("Planted.cs", planted);
        var violation = Assert.Single(violations);
        Assert.Contains("Thread.Sleep", violation, StringComparison.Ordinal);
        Assert.Contains("before an assertion", violation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Fails_On_A_Planted_Sampling_Loop_Budget()
    {
        // The hand-rolled WaitUntil shape: a literal polling budget inside a sampling loop.
        var planted = "public void Test()\n{\n    while (!ready())\n    {\n        " + "Task." + "Delay(20);\n    }\n}\n";

        var violations = FindViolations("Planted.cs", planted);
        var violation = Assert.Single(violations);
        Assert.Contains("Task.Delay", violation, StringComparison.Ordinal);
        Assert.Contains("sampling loop", violation, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Allows_A_Documented_Margin_Beat_And_Ratio_Budgets()
    {
        // A delay carrying the justification marker is a margin beat, not a violation…
        var beat = "public void Test()\n{\n    " + "Task." + "Delay(200); // a documented " + MarginBeatMarker + " — nothing else may stack onto it\n    " + "Assert." + "Single(rows);\n}\n";
        Assert.Empty(FindViolations("Planted.cs", beat));

        // …and a budget expressed as a product-interval ratio is not a literal delay at all.
        var ratio = "public void Test()\n{\n    await " + "Wait." + "UntilAsync(() => done(), " + "TimingBudget." + "Reaper(2, timeout));\n    " + "Assert." + "True(done());\n}\n";
        Assert.Empty(FindViolations("Planted.cs", ratio));

        // A delay whose argument is a variable (an injected seam's own pacing) is not a literal budget.
        var variable = "public void Test()\n{\n    " + "Task." + "Delay(beat);\n    " + "Assert." + "True(done());\n}\n";
        Assert.Empty(FindViolations("Planted.cs", variable));
    }

    /// <summary>The scan itself, over one file's source — the planted-violation tests above pin it without
    /// touching the tree. Violations: (a) a statement-level <c>Thread.Sleep</c>/<c>Task.Delay</c> with a literal
    /// argument whose next code line is an assertion, and (b) the same inside a <c>while</c> body (a sampling
    /// loop) — unless the line or the line above carries the margin-beat justification.</summary>
    internal static List<string> FindViolations(string fileName, string source)
    {
        var violations = new List<string>();
        var code = TestSourceScanner.StripComments(source);
        var rawLines = source.Replace("\r\n", "\n").Split('\n');
        var codeLines = code.Replace("\r\n", "\n").Split('\n');

        // Built at runtime so this guard's own source never contains the forbidden shapes.
        var sleepPattern = new Regex(@"^\s*(await\s+)?Thread\.Sleep\(\s*-?[0-9_]", RegexOptions.CultureInvariant);
        var delayLiteralPattern = new Regex(@"^\s*(await\s+)?Task\.Delay\(\s*(?:[0-9_]|TimeSpan\.From(?:MilliSeconds|Seconds|Minutes)\(\s*-?[0-9_])", RegexOptions.CultureInvariant);
        var whilePattern = new Regex(@"\bwhile\s*\(", RegexOptions.CultureInvariant);

        var depth = 0;
        var whileScopes = new List<(int Depth, bool Opened)>(); // each open `while` header's depth; its body runs deeper once a brace opens
        for (int i = 0; i < codeLines.Length; i++)
        {
            var line = codeLines[i];
            var isSleep = sleepPattern.IsMatch(line);
            var isDelay = delayLiteralPattern.IsMatch(line);
            if (isSleep || isDelay)
            {
                var what = isSleep ? "Thread.Sleep" : "Task.Delay";
                var inSamplingLoop = whileScopes.Any(s => s.Opened && depth > s.Depth);
                var beforeAssertion = false;
                for (int j = i + 1; j < codeLines.Length; j++)
                {
                    var next = codeLines[j].Trim();
                    if (next.Length == 0)
                    {
                        continue;
                    }

                    beforeAssertion = next.Contains("Assert.", StringComparison.Ordinal);
                    break;
                }

                if (inSamplingLoop || beforeAssertion)
                {
                    // The documented-margin-beat escape is for Task.Delay only (spec #617: "Task.Delay as a
                    // documented margin beat … is allowed"); a raw Thread.Sleep in either shape is always a
                    // violation — a real-time window rides Wait.SettleAsync/UntilAsync with a TimingBudget.
                    if (isSleep || !IsJustifiedMarginBeat(rawLines, i))
                    {
                        var shape = inSamplingLoop ? "inside a sampling loop" : "before an assertion";
                        violations.Add($"{fileName}:{i + 1}: {what}(<literal>) {shape} — move the wait onto Wait/TimingBudget, or document it as a {MarginBeatMarker}");
                    }
                }
            }

            if (whilePattern.IsMatch(line) && !line.TrimEnd().EndsWith(';'))
            {
                whileScopes.Add((depth, false)); // a `while (…);` one-liner or a do-while's tail has no body to track
            }

            depth += line.Count('{') - line.Count('}');
            for (var s = whileScopes.Count - 1; s >= 0; s--)
            {
                if (!whileScopes[s].Opened && depth > whileScopes[s].Depth)
                {
                    whileScopes[s] = (whileScopes[s].Depth, true); // the body opened — lines below it are inside
                }
            }
            while (whileScopes.Count > 0 && ((whileScopes[^1].Opened && depth <= whileScopes[^1].Depth) || (!whileScopes[^1].Opened && depth < whileScopes[^1].Depth)))
            {
                whileScopes.RemoveAt(whileScopes.Count - 1); // the body closed (or a braceless one-liner's scope ended)
            }
        }

        return violations;
    }

    /// <summary>The delay line, or the line above it, carries the margin-beat justification comment.</summary>
    private static bool IsJustifiedMarginBeat(string[] rawLines, int index)
    {
        for (int i = Math.Max(0, index - 1); i <= Math.Min(rawLines.Length - 1, index); i++)
        {
            if (TestSourceScanner.CommentOf(rawLines[i]).Contains(MarginBeatMarker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
