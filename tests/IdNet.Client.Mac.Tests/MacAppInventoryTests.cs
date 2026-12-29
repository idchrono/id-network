using IdNet.Client.App;
using IdNet.Client.Mac;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS app inventory (plan macos-app-groups step 4) over temp-dir trees of <c>.app</c> bundles with XML and binary
/// Info.plist files: labels and their fallbacks, nesting depth, never descending into a bundle, bundles without an id, dedupe by
/// bundle id (first root wins), ordering, missing roots, and <see cref="MacAppInventory.ReadBundleId"/>. Runs on any OS — nothing
/// under /Applications is read.</summary>
public sealed class MacAppInventoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-mac-inventory-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lists_Xml_And_Binary_Bundles_With_Label_Fallbacks()
    {
        var root = Dir("Applications");
        XmlBundle(root, "Safari.app", "com.apple.Safari", displayName: "Safari", name: "Safari Browser");
        BinaryBundle(root, "Visual Studio Code.app", "com.microsoft.VSCode", name: "Code");
        XmlBundle(root, "Plain.app", "org.example.plain"); // neither display name nor name → the file stem

        var apps = new MacAppInventory([root]).ListApps();

        Assert.Equal(
            [
                new LaunchableApp("Code", "com.microsoft.VSCode"),
                new LaunchableApp("Plain", "org.example.plain"),
                new LaunchableApp("Safari", "com.apple.Safari"),
            ],
            apps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Finds_Bundles_Two_Levels_Deep_But_Not_Deeper_And_Never_Inside_A_Bundle()
    {
        var root = Dir("Applications");
        XmlBundle(root, Path.Combine("Utilities", "Terminal.app"), "com.apple.Terminal", name: "Terminal");
        XmlBundle(root, Path.Combine("A", "B", "Deep.app"), "org.example.deep", name: "Deep");
        XmlBundle(root, "Google Chrome.app", "com.google.Chrome", name: "Google Chrome");
        XmlBundle(root, Path.Combine("Google Chrome.app", "Contents", "Helper.app"), "com.google.Chrome.helper", name: "Helper");
        XmlBundle(root, Path.Combine("Google Chrome.app", "Nested.app"), "com.google.Chrome.nested", name: "Nested");

        var ids = new MacAppInventory([root]).ListApps().Select(a => a.Package);

        Assert.Equal(["com.google.Chrome", "com.apple.Terminal"], ids);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Skips_Bundles_Without_An_Id_Or_A_Readable_Plist()
    {
        var root = Dir("Applications");
        XmlBundle(root, "NoId.app", bundleId: null, name: "No Id");
        Directory.CreateDirectory(Path.Combine(root, "Empty.app"));
        WriteInfo(root, "Broken.app", "<plist><dict><key>CFBundleIdentifier</key>"u8.ToArray());
        WriteInfo(root, "BrokenBinary.app", [.. "bplist00"u8, 1, 2, 3]);
        XmlBundle(root, "Blank.app", bundleId: "   ", name: "Blank");
        XmlBundle(root, "Good.app", "org.example.good", name: "Good");

        var apps = new MacAppInventory([root]).ListApps();

        Assert.Equal([new LaunchableApp("Good", "org.example.good")], apps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Duplicate_Bundle_Ids_Are_Listed_Once_From_The_First_Root()
    {
        var system = Dir("Applications");
        var user = Dir(Path.Combine("Users", "alice", "Applications"));
        XmlBundle(system, "Firefox.app", "org.mozilla.firefox", name: "Firefox");
        BinaryBundle(user, "Firefox Copy.app", "org.mozilla.firefox", name: "Firefox (old)");
        BinaryBundle(user, "Telegram.app", "ru.keepcoder.Telegram", name: "Telegram");

        var apps = new MacAppInventory([system, Path.Combine(_root, "missing"), user]).ListApps();

        Assert.Equal(
            [new LaunchableApp("Firefox", "org.mozilla.firefox"), new LaunchableApp("Telegram", "ru.keepcoder.Telegram")],
            apps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Orders_By_Label_Case_Insensitively_Then_By_Id()
    {
        var root = Dir("Applications");
        XmlBundle(root, "b.app", "org.b", name: "beta");
        XmlBundle(root, "A2.app", "org.a2", name: "Alpha");
        XmlBundle(root, "A1.app", "org.a1", name: "alpha");
        XmlBundle(root, "C.app", "org.c", name: "Charlie");

        var ids = new MacAppInventory([root]).ListApps().Select(a => a.Package);

        Assert.Equal(["org.a1", "org.a2", "org.b", "org.c"], ids);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ReadBundleId_Reads_Both_Formats_And_Answers_Null_Otherwise()
    {
        var root = Dir("Applications");
        XmlBundle(root, "X.app", "org.example.x");
        BinaryBundle(root, "Y.app", "org.example.y");

        Assert.Equal("org.example.x", MacAppInventory.ReadBundleId(Path.Combine(root, "X.app")));
        Assert.Equal("org.example.y", MacAppInventory.ReadBundleId(Path.Combine(root, "Y.app")));
        Assert.Null(MacAppInventory.ReadBundleId(Path.Combine(root, "Missing.app")));
    }

    // ---- fixtures ------------------------------------------------------------------------------------------

    private string Dir(string relative)
    {
        var dir = Path.Combine(_root, relative);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>An XML Info.plist the way Xcode writes it (DOCTYPE with an external DTD that must not be fetched).</summary>
    private static void XmlBundle(string root, string bundle, string? bundleId, string? displayName = null, string? name = null)
    {
        var entries = new List<string> { "<key>CFBundleExecutable</key><string>main</string>", "<key>LSMinimumSystemVersion</key><integer>11</integer>" };
        if (bundleId is not null) { entries.Add($"<key>CFBundleIdentifier</key><string>{bundleId}</string>"); }
        if (displayName is not null) { entries.Add($"<key>CFBundleDisplayName</key><string>{displayName}</string>"); }
        if (name is not null) { entries.Add($"<key>CFBundleName</key><string>{name}</string>"); }
        entries.Add("<key>CFBundleDocumentTypes</key><array><dict><key>CFBundleTypeName</key><string>Doc</string></dict></array>");

        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            """ + string.Join("\n", entries) + "\n</dict>\n</plist>\n";
        WriteInfo(root, bundle, System.Text.Encoding.UTF8.GetBytes(xml));
    }

    private static void BinaryBundle(string root, string bundle, string bundleId, string? name = null)
    {
        var dict = new Dictionary<string, object> { ["CFBundleIdentifier"] = bundleId, ["CFBundlePackageType"] = "APPL", ["LSRequiresNativeExecution"] = true };
        if (name is not null) { dict["CFBundleName"] = name; }

        WriteInfo(root, bundle, BplistWriter.Write(dict));
    }

    private static void WriteInfo(string root, string bundle, byte[] content)
    {
        var contents = Path.Combine(root, bundle, "Contents");
        Directory.CreateDirectory(contents);
        File.WriteAllBytes(Path.Combine(contents, "Info.plist"), content);
    }
}
