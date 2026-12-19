namespace IdNet.Core.Net;

/// <summary>A dedicated pf anchor loaded at runtime (issue #254) — the rule-load half shared by the macOS leak guard,
/// the DNS redirect and the exit-node NAT. macOS 26 refuses a whole-file <c>pfctl -f /etc/pf.conf</c> on a live pf ("Use of
/// -f option, could result in flushing of rules present in the main ruleset added by the system at startup"), and the host's
/// own pf.conf may not parse at all, so our rules are loaded into a child of the stock <c>anchor "com.apple/*"</c> wildcard
/// the system pf.conf already attaches. The <c>000.</c> prefix sorts before Apple's <c>0xx</c>/<c>2xx</c> children, so our
/// <c>block quick</c> — and every pass ahead of it — is evaluated first. An anchor that is not attached is inert, so "armed"
/// is only ever reported after the kernel ruleset is read back and every signature is found (<see cref="Verify"/>).
/// <para/>The temp rule file is born 0600 in a 0700 client config directory and removed after the load; the host's
/// <c>/etc/pf.conf</c> is never written or reloaded on this path.</summary>
public static class PfAnchor
{
    /// <summary>The leak guard's anchor (a child of Apple's filter wildcard).</summary>
    public const string GuardName = "com.apple/000.idnet";

    /// <summary>The DNS redirect's anchor (translation rules; task 02 loads it).</summary>
    public const string DnsName = "com.apple/000.idnet-dns";

    /// <summary>The exit-node NAT anchor (translation rules; task 02 loads it).</summary>
    public const string NatName = "com.apple/000.idnet-nat";

    /// <summary>Load <paramref name="file"/> into <paramref name="anchor"/> — one place, pinned by tests.</summary>
    public static string LoadArgs(string anchor, string file) => $"-a {anchor} -f {file}";

    /// <summary>The anchor's filter rules (<c>-s rules</c>) — the read-back "armed" proof.</summary>
    public static string ShowRulesArgs(string anchor) => $"-a {anchor} -s rules";

    /// <summary>The anchor's translation rules — <c>pfctl -sn</c> prints both <c>nat</c> and <c>rdr</c> (task 02 loads those anchors).</summary>
    public static string ShowNatArgs(string anchor) => $"-a {anchor} -s nat";

    /// <summary>Flush every rule of <paramref name="anchor"/> (best effort — removal).</summary>
    public static string FlushArgs(string anchor) => $"-a {anchor} -F all";

    /// <summary>Load <paramref name="rules"/> into <paramref name="anchor"/> and verify the kernel accepted them. Writes the
    /// rules to a unique 0600 file in <paramref name="tempDir"/> (created 0700 when missing; null = the client config
    /// directory), runs <c>pfctl -a &lt;anchor&gt; -f &lt;file&gt;</c>, reads back <c>-s rules</c> and <c>-s nat</c>, and
    /// requires every signature. A signature missing means the anchor is not what we asked for: flush it best-effort and
    /// throw. The temp file is removed in <c>finally</c>, including on a throw. Never runs <c>pfctl -n -f</c> and never
    /// touches <c>/etc/pf.conf</c> (exposed for tests: the runner and capture are seams).</summary>
    internal static void Apply(string anchor, string rules, IReadOnlyList<string> signatures, string? tempDir,
        Action<string, string> run, Func<string, string, string> capture)
    {
        // pf(4) anchors are a macOS mechanism — no Windows host loads them. The guard states that contract and satisfies
        // CA1416 for the two Unix-mode calls below (this assembly cross-compiles on plain net10.0, so the analyzer cannot
        // infer the OS); failing loudly on Windows beats silently downgrading the rules-file modes there.
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("pf anchors are a macOS mechanism (pf(4)) — no Windows host loads them");
        }

        var dir = tempDir ?? DefaultTempDirectory();
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Combine(dir, $"pf-anchor-{Guid.NewGuid():N}.conf");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite, // 0600: a copy of the firewall ruleset is not world-readable baggage
            };
            using (var stream = new FileStream(file, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(rules);
            }

            run("pfctl", LoadArgs(anchor, file));
            var observed = capture("pfctl", ShowRulesArgs(anchor)) + "\n" + capture("pfctl", ShowNatArgs(anchor));
            if (!Verify(observed, signatures))
            {
                try { run("pfctl", FlushArgs(anchor)); } catch { /* best effort — the verify failure is the real one */ }
                throw new InvalidOperationException($"pf anchor {anchor}: the loaded rules are not verified present");
            }
        }
        finally
        {
            try { File.Delete(file); } catch { /* best effort — a leftover 0600 file in the config dir is harmless */ }
        }
    }

    /// <summary>True only when EVERY signature is an ordinal substring of the observed anchor dump. Comments and tables do
    /// not survive into the kernel ruleset, so the signatures are rule fragments (pure; testable off-host).</summary>
    internal static bool Verify(string observed, IReadOnlyList<string> signatures) =>
        signatures.All(signature => observed.Contains(signature, StringComparison.Ordinal));

    /// <summary><c>$XDG_CONFIG_HOME/idnet</c>, else <c>~/.config/idnet</c> — the client config directory (macOS path; the
    /// helper is internal because only <see cref="Apply"/> needs it).</summary>
    internal static string DefaultTempDirectory()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
        {
            configHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(configHome, "idnet");
    }
}
