using System.Globalization;
using System.Reflection;

namespace IdNet.Client.Tunnel;

/// <summary>The Public Suffix List (plan captured-domains-grouping): maps a captured name to its REGISTRABLE domain (eTLD+1)
/// so the capture UI can group <c>mail.google.com</c> + <c>www.google.com</c> under one <c>google.com</c> family whose single
/// rule (<see cref="DomainRulePatterns.For"/> of the key) covers the whole subdomain tree. Last-two-labels alone would group
/// <c>mail.bbc.co.uk</c> under <c>co.uk</c> — a family rule for that key would route a whole TLD — hence the real list.
/// The list is an embedded snapshot of publicsuffix.org's <c>public_suffix_list.dat</c> (refresh: download
/// https://publicsuffix.org/list/public_suffix_list.dat over <c>Tunnel/public_suffix_list.dat</c> and rebuild). Exact,
/// wildcard (<c>*.x</c>) and exception (<c>!a.x</c>) rules follow the list's own algorithm; if the resource is missing or
/// yields no rules the instance runs in fallback mode (last two labels) — grouping degrades, capture never breaks.</summary>
public sealed class PublicSuffixList
{
    /// <summary>The embedded snapshot's manifest name (pinned by LogicalName in the csproj, independent of folder layout).</summary>
    internal const string ResourceName = "IdNet.Client.Tunnel.public_suffix_list.dat";

    private static readonly Lazy<PublicSuffixList> Default = new(
        () => FromResource(typeof(PublicSuffixList).Assembly, ResourceName), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
    private readonly HashSet<string> _wildcard = new(StringComparer.Ordinal);   // "*.x" stored as "x"
    private readonly HashSet<string> _exception = new(StringComparer.Ordinal);  // "!a.x" stored as "a.x"

    /// <summary>True when no usable list was loaded: <see cref="RegistrableDomain"/> then answers with the last two labels.</summary>
    public bool IsFallback { get; }

    private PublicSuffixList(bool fallback) => IsFallback = fallback;

    /// <summary>The registrable domain of <paramref name="name"/> per the embedded list (loaded once, lazily, thread-safe).</summary>
    public static string Registrable(string name) => Default.Value.RegistrableDomain(name);

    /// <summary>Loads from an assembly resource; a missing or unparseable resource yields a fallback-mode instance, never throws.</summary>
    internal static PublicSuffixList FromResource(Assembly assembly, string resourceName)
    {
        try
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                return Fallback("resource missing");
            }

            using var reader = new StreamReader(stream);
            return Parse(reader);
        }
        catch (Exception e) { return Fallback(e.Message); }
    }

    /// <summary>Parses list text (comments <c>//</c>, blank lines, first whitespace-delimited token per line, as the format
    /// specifies). Unicode rules are converted to their ASCII (punycode) form — captured names arrive off the DNS wire in
    /// that form. A text with zero usable rules counts as corrupt and yields a fallback-mode instance.</summary>
    internal static PublicSuffixList Parse(TextReader reader)
    {
        try
        {
            var list = new PublicSuffixList(fallback: false);
            var idn = new IdnMapping();
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                var sp = t.IndexOfAny([' ', '\t']);
                if (sp > 0)
                {
                    t = t[..sp];
                }

                var set = list._exact;
                if (t.StartsWith("!", StringComparison.Ordinal)) { set = list._exception; t = t[1..]; }
                else if (t.StartsWith("*.", StringComparison.Ordinal)) { set = list._wildcard; t = t[2..]; }
                if (t.Length == 0 || t.Contains('*'))
                {
                    continue; // the list only uses a leading "*." — anything else is not a rule we understand
                }

                string ascii;
                try { ascii = idn.GetAscii(t).ToLowerInvariant(); }
                catch (ArgumentException) { continue; } // one malformed line must not cost the whole list
                set.Add(ascii);
            }
            return list._exact.Count + list._wildcard.Count + list._exception.Count == 0 ? Fallback("no rules") : list;
        }
        catch (Exception e) { return Fallback(e.Message); }
    }

    private static PublicSuffixList Fallback(string why)
    {
        AppLog.Warn($"capture: public suffix list unavailable ({why}) — captured domains group by their last two labels");
        return new PublicSuffixList(fallback: true);
    }

    /// <summary>The eTLD+1 of <paramref name="name"/>: the public suffix (longest matching rule; an exception rule wins and
    /// drops its leftmost label; no match = the implicit "*" rule, i.e. the last label) plus one label to its left. A name
    /// with no label above its suffix — an apex suffix or a single label — is its own group. Input is normalized like
    /// <see cref="DomainRulePatterns.For"/>: trailing dot trimmed, lowercased.</summary>
    public string RegistrableDomain(string name)
    {
        var n = (name ?? "").TrimEnd('.').ToLowerInvariant();
        if (n.Length == 0)
        {
            return n;
        }

        var labels = n.Split('.');
        if (IsFallback)
        {
            return labels.Length <= 2 ? n : labels[^2] + "." + labels[^1];
        }

        var suffixLabels = 1; // the implicit "*" rule: the TLD is a public suffix even when the list does not name it
        for (var k = labels.Length; k >= 1; k--) // longest candidate first: the first hit IS the longest matching rule
        {
            var candidate = string.Join('.', labels, labels.Length - k, k);
            if (_exception.Contains(candidate)) { suffixLabels = k - 1; break; } // "!city.kobe.jp": the suffix is kobe.jp
            if (_exact.Contains(candidate)) { suffixLabels = Math.Max(suffixLabels, k); break; }
            if (k >= 2 && _wildcard.Contains(string.Join('.', labels, labels.Length - k + 1, k - 1))) { suffixLabels = Math.Max(suffixLabels, k); break; }
        }
        return labels.Length <= suffixLabels ? n : string.Join('.', labels, labels.Length - suffixLabels - 1, suffixLabels + 1);
    }
}
