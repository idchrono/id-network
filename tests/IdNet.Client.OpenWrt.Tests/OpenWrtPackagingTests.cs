using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>Static pin over the LuCI views (spec #464): LuCI calls a view's <c>render()</c> once per page load and
/// mounts what it returns, so a view must never re-render itself — <c>dom.content(node, children)</c> with
/// <c>children</c> undefined empties <c>node</c> and appends nothing (the old Connect/Disconnect handlers rebuilt the
/// page into a detached node and left the visible table stale), and each such re-render registered another
/// <c>poll.add(…, 5)</c>, one more <c>/api/state</c> request every 5 s per press. The Overview now refreshes its
/// table in place through a single <c>refresh()</c> the poll and both buttons share. There is no runtime harness for
/// LuCI's <c>view</c>/<c>rpc</c>/<c>ui</c>/<c>poll</c>/<c>dom</c> — the behaviour is checked on the device, this pins
/// the pattern.</summary>
public class OpenWrtPackagingTests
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

    private static string Relative(string path) =>
        Path.GetRelativePath(RepositoryRoot(), path).Replace(Path.DirectorySeparatorChar, '/');

    private static List<string> ViewScripts()
    {
        var root = Path.Combine(RepositoryRoot(), "packaging", "openwrt", "luci-app-idnet", "htdocs");
        Assert.True(Directory.Exists(root), "missing packaging/openwrt/luci-app-idnet/htdocs");
        return Directory.EnumerateFiles(root, "*.js", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>1-based line numbers of every occurrence of <paramref name="needle"/>.</summary>
    private static List<int> LinesWith(string text, string needle)
    {
        var lines = new List<int>();
        for (var i = 0; i < text.Length;)
        {
            var at = text.IndexOf(needle, i, StringComparison.Ordinal);
            if (at < 0)
            {
                break;
            }

            lines.Add(text[..at].Split('\n').Length);
            i = at + needle.Length;
        }

        return lines;
    }

    /// <summary>Argument count of every <c>dom.content(…)</c> call, as (line, count). Lexical: the call's
    /// parentheses are balanced and only top-level commas separate arguments.</summary>
    private static List<(int Line, int Args)> DomContentCalls(string text)
    {
        var calls = new List<(int, int)>();
        foreach (Match match in Regex.Matches(text, @"dom\.content\s*\("))
        {
            var depth = 0;
            var args = 0;
            var seen = false;
            for (var i = match.Index + match.Length - 1; i < text.Length; i++)
            {
                var c = text[i];
                if (c is '(' or '[' or '{')
                {
                    depth++;
                    continue;
                }

                if (c is ')' or ']' or '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        break;
                    }

                    continue;
                }

                if (depth == 1)
                {
                    if (!char.IsWhiteSpace(c))
                    {
                        seen = true;
                    }

                    if (c == ',')
                    {
                        args++;
                    }
                }
            }

            calls.Add((text[..match.Index].Split('\n').Length, seen ? args + 1 : 0));
        }

        return calls;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Luci_Views_Render_Once_And_Poll_Once()
    {
        var scripts = ViewScripts();
        Assert.NotEmpty(scripts);

        var offenders = new List<string>();
        foreach (var script in scripts)
        {
            var text = File.ReadAllText(script);
            var relative = Relative(script);

            // LuCI renders a view once per page load — a view never renders itself again.
            foreach (var needle in new[] { "self.render(", "this.render(" })
            {
                offenders.AddRange(LinesWith(text, needle).Select(line => $"{relative}:{line} — a view must not call {needle} (LuCI mounts render()'s return value once)"));
            }

            // dom.content(node, children): with children undefined it empties the node and appends nothing.
            offenders.AddRange(
                from call in DomContentCalls(text)
                where call.Args != 2
                select $"{relative}:{call.Line} — dom.content() needs a node and children, found {call.Args}");
        }

        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));

        // Exactly one poll per page load: one /api/state request every 5 s, not one more per button press.
        var overview = Assert.Single(scripts, s => Relative(s) == "packaging/openwrt/luci-app-idnet/htdocs/luci-static/resources/view/idnet/overview.js");
        var polls = LinesWith(File.ReadAllText(overview), "poll.add(");
        Assert.True(polls.Count == 1, $"…expected exactly one poll.add() per page load, found {polls.Count} at line(s) {string.Join(", ", polls)}");
    }
}
