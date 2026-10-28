using System.Xml;
using System.Xml.Linq;
using IdNet.Client.App;

namespace IdNet.Client.Mac;

/// <summary>The macOS <see cref="IAppInventory"/> (plan macos-app-groups step 4): the <c>.app</c> bundles of the machine —
/// <c>/Applications</c>, <c>/Applications/Utilities</c>, <c>/System/Applications</c>, <c>/System/Applications/Utilities</c> and
/// every user's <c>~/Applications</c> — because the client runs as root and the picker is machine-wide. A bundle is found at
/// most two levels below a root (<c>Root/X.app</c>, <c>Root/Folder/X.app</c>); the scan never descends into a <c>.app</c>, so
/// helper bundles nested inside an app are not listed (their flows are attributed to the outer bundle by
/// <see cref="MacSocketOwner.AppIdForExecutable"/>). Each bundle's <c>Contents/Info.plist</c> is read — XML through
/// <c>System.Xml</c>, binary through <see cref="BinaryPlist"/>, never a <c>plutil</c> subprocess — into
/// <c>LaunchableApp(label, bundleId)</c>: id = <c>CFBundleIdentifier</c> (bundles without one are skipped), label =
/// <c>CFBundleDisplayName</c> › <c>CFBundleName</c> › the bundle's file stem. The FIRST root that lists a bundle id wins (later
/// duplicates are dropped); ordered by label (case-insensitive) then id. Missing roots and unreadable bundles are skipped
/// silently. Read fresh on every call — installs and removals show up without a restart.</summary>
public sealed class MacAppInventory : IAppInventory
{
    private const string BundleSuffix = ".app";

    /// <summary>The production inventory over <see cref="DefaultRoots()"/>.</summary>
    public MacAppInventory() : this(DefaultRoots()) { }

    /// <summary>An inventory over explicit roots, highest precedence first — the test seam (temp-dir fixtures) and the production
    /// constructor's target.</summary>
    public MacAppInventory(IReadOnlyList<string> roots) => Roots = roots;

    /// <summary>The roots scanned, highest precedence first.</summary>
    public IReadOnlyList<string> Roots { get; }

    /// <summary>The system roots, then <c>/Users/*/Applications</c> (in name order).</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        List<string> roots = ["/Applications", "/Applications/Utilities", "/System/Applications", "/System/Applications/Utilities"];
        try
        {
            roots.AddRange(Directory.EnumerateDirectories("/Users")
                .Order(StringComparer.Ordinal)
                .Select(home => Path.Combine(home, "Applications")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no /Users (off-macOS) or unreadable — the system roots still answer
        }

        return roots;
    }

    public IReadOnlyList<LaunchableApp> ListApps()
    {
        var apps = new List<LaunchableApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in Roots)
        {
            foreach (var bundle in Bundles(root))
            {
                if (ReadInfo(bundle) is not { } info || Text(info, "CFBundleIdentifier") is not { } id || !seen.Add(id))
                {
                    continue; // unreadable, no bundle id, or an earlier root already listed this id
                }

                var label = Text(info, "CFBundleDisplayName") ?? Text(info, "CFBundleName") ?? Path.GetFileNameWithoutExtension(bundle);
                apps.Add(new LaunchableApp(label, id));
            }
        }

        return [.. apps.OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Package, StringComparer.Ordinal)];
    }

    /// <summary>The <c>CFBundleIdentifier</c> of the bundle directory <paramref name="appDir"/> (<c>…/X.app</c>), or null when its
    /// Info.plist is missing, unreadable or names none. Shared with <see cref="MacSocketOwner"/> (pid → bundle id).</summary>
    internal static string? ReadBundleId(string appDir) => ReadInfo(appDir) is { } info ? Text(info, "CFBundleIdentifier") : null;

    /// <summary>The <c>.app</c> directories one or two levels below <paramref name="root"/>, in name order (stable output for equal
    /// labels); a <c>.app</c> is never descended into.</summary>
    private static IEnumerable<string> Bundles(string root)
    {
        foreach (var entry in Children(root))
        {
            if (IsBundle(entry))
            {
                yield return entry;
                continue;
            }

            foreach (var nested in Children(entry).Where(IsBundle))
            {
                yield return nested;
            }
        }
    }

    private static bool IsBundle(string dir) =>
        dir.EndsWith(BundleSuffix, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(dir).Length > BundleSuffix.Length;

    /// <summary>The subdirectories of <paramref name="dir"/> (symlinked ones included — <c>/Applications/Safari.app</c> is one on
    /// recent macOS), in ordinal order; empty when the directory is missing or unreadable.</summary>
    private static IReadOnlyList<string> Children(string dir)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The top-level string values of <c>appDir/Contents/Info.plist</c> (binary or XML), or null when it is missing or
    /// malformed.</summary>
    private static IReadOnlyDictionary<string, object>? ReadInfo(string appDir)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(appDir, "Contents", "Info.plist"));
            return BinaryPlist.IsBinaryPlist(bytes) ? BinaryPlist.ReadDictionary(bytes) : ReadXmlDictionary(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or XmlException)
        {
            return null;
        }
    }

    /// <summary>The top-level <c>&lt;dict&gt;</c> of an XML plist: each <c>&lt;key&gt;</c> with the <c>&lt;string&gt;</c> after it
    /// (other value types are not needed and dropped). The DOCTYPE's external DTD is ignored, never fetched.</summary>
    private static IReadOnlyDictionary<string, object> ReadXmlDictionary(byte[] bytes)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(bytes), settings);
        var dict = XDocument.Load(reader).Root?.Element("dict") ?? throw new FormatException("plist: no top-level <dict>");
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        string? key = null;
        foreach (var element in dict.Elements())
        {
            if (element.Name.LocalName == "key")
            {
                key = element.Value;
                continue;
            }

            if (key is not null && element.Name.LocalName == "string")
            {
                values.TryAdd(key, element.Value);
            }

            key = null;
        }

        return values;
    }

    /// <summary>The trimmed, non-empty string value of <paramref name="key"/>, or null.</summary>
    private static string? Text(IReadOnlyDictionary<string, object> info, string key) =>
        info.TryGetValue(key, out var value) && value is string s && s.Trim() is { Length: > 0 } trimmed ? trimmed : null;
}
