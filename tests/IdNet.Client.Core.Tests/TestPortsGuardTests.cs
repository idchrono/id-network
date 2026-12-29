using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #545 source guard: tests must construct client apps/engines through the single fixtures helper (which
/// requests an OS-assigned ephemeral resolver port), never directly, and the removed mutable bind-port identifier must
/// not come back. Comments are stripped before matching; the error names the offending file and its replacement.</summary>
public sealed class TestPortsGuardTests
{
    private static readonly string[] ConstructionHelpers =
    [
        "Testing/TestClientApp.cs",
    ];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Test_Files_Do_Not_Bypass_The_Ephemeral_Port_Construction_Helper()
    {
        // Spec #621: the scan root is the whole tests/ tree (all ten projects + the shared Testing/ helpers), not the
        // old single tests/IdNet.Tests — a direct construction anywhere in the suite is a violation.
        var root = Path.Combine(RepositoryRoot(), "tests");
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(seg => seg is "bin" or "obj"))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        // Built at runtime so this guard file's own source never contains the literal forbidden snippets.
        var desktopPattern = new Regex(@"\bnew\s+(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\.)*" + "DesktopApp" + @"\s*\(", RegexOptions.CultureInvariant);
        var enginePattern = new Regex(@"\bnew\s+(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\.)*" + "Engine" + @"\s*\(", RegexOptions.CultureInvariant);
        // Target-typed new( anywhere the target type is DesktopApp/Engine: declaration/assignment, expression-bodied
        // member (=> new(, the EngineConnectFailureTests shape), or return new( inside a member of that return type.
        static Regex TargetTypedPattern(string typeName) => new(
            @"\b(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\.)*" + typeName + @"(?:\s*\?)?\s+(?:" +
            @"[A-Za-z_][A-Za-z0-9_]*\s*=\s*" +
            @"|[A-Za-z_][A-Za-z0-9_]*\s*(?:\([^)]*\))?\s*=>\s*" +
            @"|[A-Za-z_][A-Za-z0-9_]*\s*(?:\([^)]*\))?\s*\{(?:[^{}]|\{[^{}]*\})*?\breturn\s+" +
            @")new\s*\(",
            RegexOptions.CultureInvariant);
        var desktopTargetTypedPattern = TargetTypedPattern("DesktopApp");
        var engineTargetTypedPattern = TargetTypedPattern("Engine");
        var removedIdentifier = new Regex(@"\b" + "Dns" + "BindPort" + @"\b", RegexOptions.CultureInvariant);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (ConstructionHelpers.Contains(relative, StringComparer.Ordinal))
            {
                continue;
            }

            var code = StripComments(File.ReadAllText(file));
            foreach (Match m in desktopPattern.Matches(code))
            {
                violations.Add($"{relative}:{LineOf(code, m.Index)}: direct " + "new " + "DesktopApp(" + " — use TestClientApp.Create(...) (resolverBindPort defaults to 0)");
            }

            foreach (Match m in enginePattern.Matches(code))
            {
                violations.Add($"{relative}:{LineOf(code, m.Index)}: direct " + "new " + "Engine(" + " — use TestClientApp.CreateEngine(...) or TestClientApp.Create(...) (resolverBindPort defaults to 0)");
            }

            foreach (Match m in desktopTargetTypedPattern.Matches(code))
            {
                violations.Add($"{relative}:{LineOf(code, m.Index)}: target-typed " + "new(" + " for " + "DesktopApp" + " — use TestClientApp.Create(...) (resolverBindPort defaults to 0)");
            }

            foreach (Match m in engineTargetTypedPattern.Matches(code))
            {
                violations.Add($"{relative}:{LineOf(code, m.Index)}: target-typed " + "new(" + " for " + "Engine" + " — use TestClientApp.CreateEngine(...) or TestClientApp.Create(...) (resolverBindPort defaults to 0)");
            }

            foreach (Match m in removedIdentifier.Matches(code))
            {
                violations.Add($"{relative}:{LineOf(code, m.Index)}: removed identifier " + "Dns" + "BindPort" + " — request a port through TestClientApp.Create(..., resolverBindPort: ...) and read the actual port from Engine.LocalResolverPort / DnsStatus.Port");
            }
        }

        Assert.True(violations.Count == 0, "test files bypass the ephemeral-port construction helper:\n" + string.Join("\n", violations));
    }

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    /// <summary>Removes C# line and block comments while preserving newlines and string/char literal contents (a
    /// <c>//</c> or <c>/*</c> inside a string is not a comment). Handles regular, verbatim and raw string literals.</summary>
    private static string StripComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n')
                    {
                        sb.Append('\n');
                    }
                    i++;
                }
                i = Math.Min(i + 2, source.Length);
                continue;
            }

            if (c == '"' && i + 2 < source.Length && source[i + 1] == '"' && source[i + 2] == '"')
            {
                // Raw string literal: capture through the matching run of at least three quotes.
                var quotes = 0;
                while (i < source.Length && source[i] == '"')
                {
                    quotes++;
                    i++;
                }
                sb.Append('"');
                var closing = new string('"', quotes);
                var end = source.IndexOf(closing, i, StringComparison.Ordinal);
                if (end < 0)
                {
                    sb.Append(source, i, source.Length - i);
                    break;
                }
                sb.Append(source, i, end - i);
                sb.Append(closing);
                i = end + quotes;
                continue;
            }

            if (c == '"')
            {
                var verbatim = sb.Length > 0 && sb[^1] == '@';
                sb.Append(c);
                i++;
                while (i < source.Length)
                {
                    var ch = source[i];
                    sb.Append(ch);
                    i++;
                    if (verbatim)
                    {
                        if (ch == '"')
                        {
                            if (i < source.Length && source[i] == '"')
                            {
                                sb.Append('"');
                                i++;
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                    else if (ch == '\\' && i < source.Length)
                    {
                        sb.Append(source[i]);
                        i++;
                    }
                    else if (ch == '"')
                    {
                        break;
                    }
                }
                continue;
            }

            if (c == '\'')
            {
                sb.Append(c);
                i++;
                while (i < source.Length)
                {
                    var ch = source[i];
                    sb.Append(ch);
                    i++;
                    if (ch == '\\' && i < source.Length)
                    {
                        sb.Append(source[i]);
                        i++;
                    }
                    else if (ch == '\'')
                    {
                        break;
                    }
                }
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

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
