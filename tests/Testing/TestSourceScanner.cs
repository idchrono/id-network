using System.Text;

namespace IdNet.Tests;

/// <summary>Spec #617: the source-scanning mechanics the test-source guards (<see cref="TimingGuardTests"/>,
/// <see cref="EngineSessionCollectionTests"/>) share — the same shape <see cref="TestPortsGuardTests"/> uses:
/// walk the test tree, strip comments before pattern matching (but keep the per-line comment text when a rule
/// needs to see a justification), and report file:line violations.</summary>
internal static class TestSourceScanner
{
    /// <summary>Every test source file in the whole <c>tests/</c> tree — all ten per-product test projects plus the
    /// shared <c>Testing/</c> helpers (bin/obj excluded), ordered for stable reports. Spec #621 rescoped the scan root
    /// from the old single <c>tests/IdNet.Tests</c> to <c>tests/</c> so the source guards see every project.</summary>
    internal static List<string> EnumerateTestSources()
    {
        var root = Path.Combine(RepositoryRoot(), "tests");
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(seg => seg is "bin" or "obj"))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The file name (not path) of a scanned source, for membership lists.</summary>
    internal static string NameOf(string path) => Path.GetFileName(path);

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IdNet.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary>The 1-based line number of a character index in <paramref name="text"/>.</summary>
    internal static int LineOf(string text, int index)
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
    /// <c>//</c> or <c>/*</c> inside a string is not a comment). Handles regular, verbatim and raw string literals.
    /// Same walker as <see cref="TestPortsGuardTests"/> — the guards match patterns on the stripped code.</summary>
    internal static string StripComments(string source)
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

    /// <summary>The comment text of one raw source line (everything from the first <c>//</c> that is not inside a
    /// string, or the whole line for a <c>///</c> doc line) — the guards read justifications from this, the pattern
    /// matches from <see cref="StripComments"/>.</summary>
    internal static string CommentOf(string rawLine)
    {
        var i = 0;
        var inString = false;
        while (i < rawLine.Length)
        {
            var c = rawLine[i];
            if (inString)
            {
                if (c == '\\' && i + 1 < rawLine.Length)
                {
                    i += 2;
                    continue;
                }
                if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c == '/' && i + 1 < rawLine.Length && rawLine[i + 1] == '/')
            {
                return rawLine[(i + 2)..].Trim();
            }
            i++;
        }
        return string.Empty;
    }

    /// <summary>Strips comments AND blanks the contents of string and character literals in one walk, keeping the
    /// code structure, the quote characters and every newline — a guard that counts braces or matches code shapes
    /// runs this, so a <c>{</c> inside an interpolated JSON fixture or a <c>'}'</c> char literal cannot skew its
    /// brace matching, an <c>Assert.</c> text inside a string or a comment is not mistaken for an assertion, and an
    /// apostrophe inside a comment cannot open a phantom string. Handles regular, verbatim, raw and interpolated
    /// strings: an interpolation's <c>{expr}</c> holes (with their nested strings) are parsed through rather than
    /// desynced on. One walk, not <see cref="StripComments"/> followed by string blanking:
    /// each alone desyncs on the other's territory (a hole's nested quote, a comment's apostrophe).</summary>
    internal static string StripCommentsAndStrings(string source)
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
                // Raw string literal (raw-interpolated included — its $ prefix is code, the quote run starts the
                // raw region): keep the opening/closing quote runs and the newlines inside, blank the rest.
                var quotes = 0;
                while (i < source.Length && source[i] == '"')
                {
                    quotes++;
                    i++;
                }

                sb.Append('"', quotes);
                var closing = new string('"', quotes);
                var end = source.IndexOf(closing, i, StringComparison.Ordinal);
                if (end < 0)
                {
                    for (; i < source.Length; i++)
                    {
                        if (source[i] == '\n')
                        {
                            sb.Append('\n');
                        }
                    }

                    break;
                }

                for (var j = i; j < end; j++)
                {
                    if (source[j] == '\n')
                    {
                        sb.Append('\n');
                    }
                }

                sb.Append(closing);
                i = end + quotes;
                continue;
            }

            if (c == '@' && i + 1 < source.Length && source[i + 1] == '$' && i + 2 < source.Length && source[i + 2] == '"')
            {
                sb.Append("@\"");
                i += 3;
                SkipInterpolated(source, ref i, sb, verbatim: true);
                continue;
            }

            if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
            {
                sb.Append("@\"");
                i += 2;
                SkipPlain(source, ref i, sb, verbatim: true);
                continue;
            }

            if (c == '$' && i + 1 < source.Length && source[i + 1] == '"')
            {
                sb.Append("$\"");
                i += 2;
                SkipInterpolated(source, ref i, sb, verbatim: false);
                continue;
            }

            if (c == '"')
            {
                sb.Append('"');
                i++;
                SkipPlain(source, ref i, sb, verbatim: false);
                continue;
            }

            if (c == '\'')
            {
                sb.Append('\'');
                i++;
                SkipChar(source, ref i, sb);
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>Blank a regular or verbatim string's contents — <paramref name="i"/> sits just past the opening
    /// quote. Keeps the closing quote and any newlines; a verbatim <c>""</c> is an escaped quote, a regular
    /// <c>\x</c> an escape pair.</summary>
    private static void SkipPlain(string source, ref int i, StringBuilder sb, bool verbatim)
    {
        while (i < source.Length)
        {
            var ch = source[i];
            i++;
            if (verbatim)
            {
                if (ch == '"')
                {
                    if (i < source.Length && source[i] == '"')
                    {
                        i++; // a "" escape inside a verbatim string
                    }
                    else
                    {
                        sb.Append('"');
                        return;
                    }
                }
                else if (ch == '\n')
                {
                    sb.Append('\n');
                }
            }
            else if (ch == '\\' && i < source.Length)
            {
                i++; // an escape pair — neither half can end the string
            }
            else if (ch == '"')
            {
                sb.Append('"');
                return;
            }
            else if (ch == '\n')
            {
                sb.Append('\n'); // keep line alignment even where a string may not legally span one
            }
        }
    }

    /// <summary>Blank an interpolated string's contents — literal segments and <c>{expr}</c> holes alike — with
    /// <paramref name="i"/> just past the opening quote. Hole braces are tracked (and nested strings skipped) so
    /// the scan never desyncs on a hole's quotes; the holes' own braces are balanced, so blanking them keeps a
    /// later brace count exact.</summary>
    private static void SkipInterpolated(string source, ref int i, StringBuilder sb, bool verbatim)
    {
        var holeDepth = 0;
        while (i < source.Length)
        {
            var ch = source[i];
            if (holeDepth > 0)
            {
                if (ch == '{')
                {
                    holeDepth++;
                    i++;
                }
                else if (ch == '}')
                {
                    holeDepth--;
                    i++;
                }
                else if (ch == '"')
                {
                    i++;
                    SkipPlain(source, ref i, sb, verbatim: false);
                }
                else if (ch == '\'')
                {
                    i++;
                    SkipChar(source, ref i, sb);
                }
                else
                {
                    if (ch == '\n')
                    {
                        sb.Append('\n');
                    }

                    i++;
                }

                continue;
            }

            if (!verbatim && ch == '\\' && i + 1 < source.Length)
            {
                i += 2; // a \" escape in the literal segment
                continue;
            }

            if (ch == '{' && i + 1 < source.Length && source[i + 1] == '{')
            {
                i += 2; // an escaped {{ in the literal segment
                continue;
            }

            if (ch == '}' && i + 1 < source.Length && source[i + 1] == '}')
            {
                i += 2;
                continue;
            }

            if (ch == '{')
            {
                holeDepth++;
                i++;
                continue;
            }

            if (verbatim && ch == '"' && i + 1 < source.Length && source[i + 1] == '"')
            {
                i += 2; // a "" escape in a verbatim interpolated literal segment
                continue;
            }

            if (ch == '"')
            {
                sb.Append('"');
                i++;
                return;
            }

            if (ch == '\n')
            {
                sb.Append('\n');
            }

            i++;
        }
    }

    /// <summary>Blank a character literal's contents — <paramref name="i"/> sits just past the opening quote.</summary>
    private static void SkipChar(string source, ref int i, StringBuilder sb)
    {
        while (i < source.Length)
        {
            var ch = source[i];
            i++;
            if (ch == '\\' && i < source.Length)
            {
                i++;
            }
            else if (ch == '\'')
            {
                sb.Append('\'');
                return;
            }
            else if (ch == '\n')
            {
                sb.Append('\n');
            }
        }
    }
}
