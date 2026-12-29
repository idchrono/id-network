using System.IO;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #215's retirement gate: the six install/deploy shell scripts are gone and no tracked file outside the
/// knowledge base still tells anyone to run them. The names are assembled from parts so this test never matches itself,
/// and the scan skips build output, packages, the scratch tree and the historical knowledge base.</summary>
public class ShellScriptsRetiredTests
{
    private static readonly string[] Retired =
    [
        "deploy-" + "client-node.sh",
        "deploy-" + "server.sh",
        "install-service-" + "linux.sh",
        "install-service-" + "macos.sh",
        "install-service-" + "windows.ps1",
    ];

    private static readonly string[] SkippedDirectories = [".git", ".tmp", "knowledge-base", "node_modules", "bin", "obj", "artifacts"];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retired_scripts_do_not_exist()
    {
        var root = RepositoryRoot();

        foreach (var name in Retired)
        {
            Assert.False(File.Exists(Path.Combine(root, "scripts", name)), $"scripts/{name} is retired (spec #215) — its job lives in the binary's install-service verb");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_live_reference_to_a_retired_script_remains()
    {
        var root = RepositoryRoot();
        var offenders = new List<string>();

        foreach (var file in EnumerateFiles(root))
        {
            if (new FileInfo(file).Length > 1_000_000)
            {
                continue; // generated bundles/binaries — nothing runnable is documented in them
            }

            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception)
            {
                continue; // unreadable/binary — not a documentation surface
            }

            foreach (var name in Retired)
            {
                if (text.Contains(name, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} -> {name}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] subdirs;
            string[] files;
            try
            {
                subdirs = Directory.GetDirectories(dir);
                files = Directory.GetFiles(dir);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (SkippedDirectories.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                pending.Push(sub);
            }
        }
    }

    /// <summary>The repository root: the first ancestor of the test binary holding <c>IdNet.slnx</c>.</summary>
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
