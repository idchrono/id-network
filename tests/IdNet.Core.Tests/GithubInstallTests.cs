using System.Text.RegularExpressions;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #386's GitHub script install surface: INSTALL.md linked from the README carries the five copyable
/// platform commands, every raw path resolves to a committed script under <c>install/</c>, and every static bootstrap
/// reads the official signed release manifest URL (<see cref="UpdateFeeds.OfficialRoot"/> + manifest.json) without
/// rendered placeholders. The runtime behavior of the POSIX and PowerShell scripts is covered by
/// <c>scripts/tests/github-install.test.sh</c> (CI's script-tests job) and the PowerShell 7 harness
/// <c>scripts/tests/github-install.test.ps1</c> (CI's script-tests-windows job).</summary>
public class GithubInstallTests
{
    private const string RawRoot = "https://raw.githubusercontent.com/idchrono/id-network/master/install/";
    private const string ManifestUrl = "https://github.com/idchrono/id-network/releases/latest/download/manifest.json";
    private const string ReleasesUrl = "https://github.com/idchrono/id-network/releases/latest";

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

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    private static int CountExactLines(string text, string line) =>
        text.Split('\n').Count(l => l.TrimEnd('\r') == line);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Readme_Links_Install_Md_And_Install_Md_Carries_The_Five_Platform_Commands()
    {
        var root = RepositoryRoot();
        var readme = Read("README.md");
        Assert.Contains("[INSTALL.md](INSTALL.md)", readme, StringComparison.Ordinal);
        Assert.Contains("## Install", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("one command the server's", readme, StringComparison.Ordinal);

        var install = Read("INSTALL.md");
        var unix = $"curl -fsSL {RawRoot}install.sh | sudo sh";
        // spec #462: the Windows line carries the TLS 1.2 prefix (3072 = Tls12), which Windows PowerShell 5.1
        // does not enable by default on hosts whose SecurityProtocol defaults to Ssl3, Tls.
        var tls = "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; ";
        var windows = $"{tls}irm {RawRoot}install.ps1 | iex";
        var server = $"curl -fsSL {RawRoot}install-server.sh | sudo sh";
        var openwrt = $"curl -fsSL {RawRoot}install-openwrt.sh | sh";

        // Five copyable one-line platform commands: Linux x64/arm64 + macOS Apple Silicon share install.sh.
        Assert.Equal(2, CountExactLines(install, unix));
        Assert.Equal(1, CountExactLines(install, windows));
        Assert.Equal(1, CountExactLines(install, server));
        Assert.Equal(1, CountExactLines(install, openwrt));

        // Flag pass-through examples, re-run-updates rule, Android APK link and stable-only note.
        Assert.Contains("sudo sh -s -- --join 'https://<server>/join/<token>'", install, StringComparison.Ordinal);
        Assert.Equal(1, CountExactLines(install, $"$env:IDNET_JOIN = 'https://<server>/join/<token>'; {windows}"));
        Assert.Contains("sudo sh -s -- --force --web-port 8787", install, StringComparison.Ordinal); // spec #461: root unit by default, --force migrates an idnet one
        Assert.Contains("sh -s -- --join 'https://<server>/join/<token>' --web-host 192.168.1.1", install, StringComparison.Ordinal);
        Assert.Contains("Re-running", install, StringComparison.Ordinal);
        Assert.Contains("update", install, StringComparison.Ordinal);
        Assert.Contains(ReleasesUrl, install, StringComparison.Ordinal);
        Assert.Contains("Android", install, StringComparison.Ordinal);
        Assert.Contains("APK", install, StringComparison.Ordinal);
        Assert.Contains("stable", install, StringComparison.Ordinal);
        Assert.Contains("prerelease", install, StringComparison.Ordinal);
        Assert.Contains(ManifestUrl, install, StringComparison.Ordinal);
        Assert.Contains("Linux arm64", install, StringComparison.Ordinal);

        // Every raw path in INSTALL.md resolves to a committed script under install/ (pinned to master).
        var rawFiles = Regex.Matches(install, Regex.Escape(RawRoot) + @"([A-Za-z0-9._-]+)")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["install-openwrt.sh", "install-server.sh", "install.ps1", "install.sh"], rawFiles);
        foreach (var file in rawFiles)
        {
            Assert.True(File.Exists(Path.Combine(root, "install", file)), $"install/{file} referenced by INSTALL.md does not exist");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_docs_say_the_scripts_check_sha256_not_the_manifest_signature()
    {
        // Spec #463: the docs state what the scripts actually check — the artifact's SHA-256 against the manifest —
        // and that the manifest's Ed25519 signature is not verified by them (clients verify it on updates).
        var install = Read("INSTALL.md");
        Assert.Contains("## What the scripts check", install, StringComparison.Ordinal);
        Assert.Contains("do not verify the manifest's Ed25519 signature", install, StringComparison.Ordinal);

        var readme = Read("README.md");
        Assert.DoesNotContain("verifies the release", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("verifies the current release", readme, StringComparison.Ordinal);

        var deployRun = Read("knowledge-base", "guides", "deploy-run.md");
        Assert.DoesNotContain("verifies the release", deployRun, StringComparison.Ordinal);
        Assert.DoesNotContain("verifies the current release", deployRun, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Docs_do_not_call_the_repository_private()
    {
        // Spec #463: the repository is public (the official feed's hard requirement) — no doc may still call it private
        // or frame going public as a pending operator action.
        foreach (var parts in new[]
        {
            new[] { "AGENTS.md" },
            new[] { "knowledge-base", "guides", "deploy-run.md" },
            new[] { "knowledge-base", "features", "client-updates", "official-update-feed.md" },
        })
        {
            var text = Read(parts);
            Assert.DoesNotContain("(private)", text, StringComparison.Ordinal);
            Assert.DoesNotContain("must be **public**", text, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Install_Script_Reads_The_Official_Manifest_Url_And_Has_No_Placeholders()
    {
        var scripts = new[] { "install.sh", "install.ps1", "install-server.sh", "install-openwrt.sh" };
        foreach (var file in scripts)
        {
            var text = Read("install", file);
            Assert.Contains(UpdateFeeds.OfficialRoot + "manifest.json", text, StringComparison.Ordinal);
            Assert.Equal(ManifestUrl, UpdateFeeds.OfficialRoot + "manifest.json");
            Assert.Contains(ReleasesUrl, text, StringComparison.Ordinal);
            Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
            Assert.DoesNotContain("}}", text, StringComparison.Ordinal);
            Assert.Contains("https://", text, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Bootstraps_Carry_Their_Platform_Sha256_And_Install_Service_Logic()
    {
        var client = Read("install", "install.sh");
        foreach (var expected in new[] { "linux-x64", "linux-arm64", "osx-arm64", "sha256", "install-service \"$@\"", "checksum mismatch" })
        {
            Assert.Contains(expected, client, StringComparison.Ordinal);
        }

        var server = Read("install", "install-server.sh");
        foreach (var expected in new[] { "server-linux-x64", "server-linux-arm64", "sha256", "install-service \"$@\"", "checksum mismatch" })
        {
            Assert.Contains(expected, server, StringComparison.Ordinal);
        }

        var openwrt = Read("install", "install-openwrt.sh");
        foreach (var expected in new[]
        {
            "openwrt-arm64", "x86_64 targets are no longer published", "/etc/openwrt_release", "24.10", "IDNET_INSTALL_TEST_ROOT",
            "install-service \"$@\"", "checksum mismatch", "ip-full", "iptables-nft", "kmod-tun", "ca-bundle", "libstdcpp6",
        })
        {
            Assert.Contains(expected, openwrt, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("openwrt-x64", openwrt, StringComparison.Ordinal); // spec #394: the x64 platform mapping is retired — arm64 only

        var ps = Read("install", "install.ps1");
        foreach (var expected in new[]
        {
            "ConvertFrom-Json", "Invoke-WebRequest", "win-x64", "Get-FileHash", "SHA256",
            "install-service", "--join", "--dry-run", "IDNET_JOIN", "DryRun", "checksum mismatch",
            "StartsWith('https://'",
            // spec #462: the iex-safe structure - the logic lives in Install-Idnet, the top level reports once and
            // only a file run exits, and Windows PowerShell gets TLS 1.2.
            "function Install-Idnet", "function Test-IdnetAdministrator", "function Invoke-IdnetInstaller",
            "if ($MyInvocation.MyCommand.Path) { exit $LASTEXITCODE }",
            "[Net.SecurityProtocolType]::Tls12", "$ProgressPreference = 'SilentlyContinue'",
        })
        {
            Assert.Contains(expected, ps, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_ps1_is_ascii_only()
    {
        // spec #462: Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page, where a non-ASCII
        // character can break parsing of a saved copy - the file must stay pure ASCII.
        var bytes = File.ReadAllBytes(Path.Combine(RepositoryRoot(), "install", "install.ps1"));
        Assert.True(bytes.All(b => b < 0x80), "install/install.ps1 must contain only ASCII bytes (spec #462)");
    }
}
