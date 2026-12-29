using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Linux;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux per-app tunnel capability's host-independent half (plan linux-per-app-split-tunnel steps 2–4, 8): the
/// <c>.desktop</c> inventory over temp-dir fixtures (visibility rules, desktop-ids, user-over-system precedence, ordering, missing
/// dirs), the cgroup v2 probe, and the host wiring that publishes the inventory only when the probe passes. Runs on any OS — no
/// file under /usr or /sys is ever read.</summary>
public sealed class LinuxDesktopAppInventoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "idnet-desktop-inventory-test-" + Guid.NewGuid().ToString("N"));

    private readonly List<DesktopApp> _apps = [];

    public void Dispose()
    {
        foreach (var app in _apps)
        {
            app.Dispose(); // stops the store file watchers before the temp dir goes
        }

        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- inventory -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lists_Visible_Applications_And_Skips_Hidden_NoDisplay_And_NonApplication_Entries()
    {
        var sys = DataDir("sys");
        Entry(sys, "firefox.desktop", "Firefox", exec: "firefox %u");
        Entry(sys, "hidden.desktop", "Hidden One", extra: "Hidden=true");
        Entry(sys, "nodisplay.desktop", "No Display", extra: "NoDisplay=true");
        Entry(sys, "link.desktop", "A Link", type: "Link");
        Entry(sys, "noname.desktop", name: null);
        File.WriteAllText(Path.Combine(sys, "applications", "readme.txt"), "[Desktop Entry]\nType=Application\nName=Not A Desktop File\n");

        var apps = new LinuxDesktopAppInventory([sys]).ListApps();

        Assert.Equal([new LaunchableApp("Firefox", "firefox")], apps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reads_Only_The_Desktop_Entry_Group_And_The_Unlocalized_Name()
    {
        var sys = DataDir("sys");
        WriteFile(sys, "org.example.Editor.desktop",
            "# comment\n[Desktop Entry]\nName[de]=Bearbeiter\nName = Editor\nType=Application\nExec=editor %F\n\n" +
            "[Desktop Action new-window]\nName=New Window\nExec=editor --new-window\nNoDisplay=true\n");

        var entry = Assert.Single(new LinuxDesktopAppInventory([sys]).Entries());

        Assert.Equal("org.example.Editor", entry.DesktopId);
        Assert.Equal("Editor", entry.Label);       // not Name[de], not the action's Name
        Assert.Equal("editor %F", entry.Exec);     // the action's Exec / NoDisplay never leak into the entry
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Subdirectory_Entries_Get_Dash_Joined_Desktop_Ids()
    {
        var sys = DataDir("sys");
        Entry(sys, Path.Combine("kde", "foo.desktop"), "Foo");
        Entry(sys, Path.Combine("a", "b", "bar.desktop"), "Bar");

        var ids = new LinuxDesktopAppInventory([sys]).ListApps().Select(a => a.Package);

        Assert.Equal(["a-b-bar", "kde-foo"], ids);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Higher_Precedence_User_Dir_Overrides_The_System_Entry_With_The_Same_Id()
    {
        var user = DataDir("user");
        var sys = DataDir("sys");
        Entry(sys, "firefox.desktop", "Firefox", exec: "firefox %u");
        Entry(user, "firefox.desktop", "My Firefox", exec: "firefox -P work %u");
        Entry(sys, "gimp.desktop", "GIMP");
        Entry(user, "gimp.desktop", "GIMP (hidden by user)", extra: "Hidden=true"); // XDG: Hidden at the user level = deleted
        Entry(sys, "only-system.desktop", "Only System");

        var inventory = new LinuxDesktopAppInventory([user, sys]);

        Assert.Equal([new LaunchableApp("My Firefox", "firefox"), new LaunchableApp("Only System", "only-system")], inventory.ListApps());
        Assert.Equal("firefox -P work %u", inventory.Find("firefox")!.Exec);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Orders_By_Label_Case_Insensitively_Then_By_Id()
    {
        var sys = DataDir("sys");
        Entry(sys, "zeta.desktop", "alpha");
        Entry(sys, "beta.desktop", "Beta");
        Entry(sys, "alpha2.desktop", "Alpha");
        Entry(sys, "alpha1.desktop", "ALPHA");

        var apps = new LinuxDesktopAppInventory([sys]).ListApps();

        Assert.Equal(["alpha1", "alpha2", "zeta", "beta"], apps.Select(a => a.Package)); // three "alpha" labels tie → id order; "Beta" last
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_Data_Dirs_And_Missing_Applications_Subdirs_Are_Tolerated()
    {
        var sys = DataDir("sys");
        Entry(sys, "firefox.desktop", "Firefox");
        var noApplications = Path.Combine(_root, "empty");
        Directory.CreateDirectory(noApplications);

        var apps = new LinuxDesktopAppInventory([Path.Combine(_root, "does-not-exist"), noApplications, sys]).ListApps();

        Assert.Equal([new LaunchableApp("Firefox", "firefox")], apps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Find_Resolves_Visible_Entries_By_Id_With_Or_Without_The_Suffix()
    {
        var sys = DataDir("sys");
        Entry(sys, "org.telegram.desktop.desktop", "Telegram", exec: "telegram-desktop -- %u");
        Entry(sys, "secret.desktop", "Secret", extra: "NoDisplay=true");
        var inventory = new LinuxDesktopAppInventory([sys]);

        Assert.Equal("telegram-desktop -- %u", inventory.Find("org.telegram.desktop")!.Exec);
        Assert.Equal("org.telegram.desktop", inventory.Find("org.telegram.desktop.desktop")!.DesktopId);
        Assert.Null(inventory.Find("secret"));
        Assert.Null(inventory.Find("nope"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Data_Dirs_Put_User_Dirs_First_And_Cover_Flatpak_And_Snap()
    {
        var dirs = LinuxDesktopAppInventory.DefaultDataDirs(xdgDataDirs: null, ownDataHome: "/root/.local/share", homeDirs: ["/home/bob", "/home/alice"]);

        Assert.Equal(
            [
                "/root/.local/share",
                Path.Combine("/home/alice", ".local", "share"),
                Path.Combine("/home/bob", ".local", "share"),
                Path.Combine("/home/alice", ".local", "share", "flatpak", "exports", "share"),
                Path.Combine("/home/bob", ".local", "share", "flatpak", "exports", "share"),
                "/usr/local/share",
                "/usr/share",
                "/var/lib/flatpak/exports/share",
                "/var/lib/snapd/desktop",
            ],
            dirs);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Data_Dirs_Honour_Xdg_Data_Dirs_Without_Duplicates()
    {
        var dirs = LinuxDesktopAppInventory.DefaultDataDirs("/opt/share:/var/lib/flatpak/exports/share/:/usr/share", ownDataHome: null, homeDirs: []);

        Assert.Equal(["/opt/share", "/var/lib/flatpak/exports/share", "/usr/share", "/var/lib/snapd/desktop"], dirs);
    }

    // ---- cgroup v2 probe + host wiring ---------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cgroup_V2_Probe_Is_Null_When_The_Controllers_File_Exists_And_Explains_Otherwise()
    {
        Directory.CreateDirectory(_root);
        var controllers = Path.Combine(_root, "cgroup.controllers");
        File.WriteAllText(controllers, "cpuset cpu io memory pids\n");

        Assert.Null(LinuxPlatform.AppSplitUnsupportedFor(controllers));
        var reason = LinuxPlatform.AppSplitUnsupportedFor(Path.Combine(_root, "missing", "cgroup.controllers"));
        Assert.NotNull(reason);
        Assert.Contains("cgroup v2", reason);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Host_Wiring_Publishes_The_Inventory_And_A_Fresh_Allowlist_Reader_On_Cgroup_V2()
    {
        Directory.CreateDirectory(_root);
        var controllers = Path.Combine(_root, "cgroup.controllers");
        File.WriteAllText(controllers, "cpu\n");
        var platform = new LinuxPlatform { CgroupControllersFile = controllers };
        var app = NewApp(platform);

        Assert.True(platform.CurrentAppRoutes().IsEmpty); // not wired yet = empty allowlist (every app routed)
        ClientHost.WireAppSplitTunnel(app, platform);

        Assert.Same(platform.Inventory, app.Apps);
        Assert.True(StatePlatform(app).GetProperty("apps").GetBoolean());
        Assert.Equal(JsonValueKind.Null, StatePlatform(app).GetProperty("appsReason").ValueKind); // supported → no reason (omitted on the wire)
        Assert.True(StatePlatform(app).GetProperty("appExitNodes").GetBoolean()); // plan traffic-rules-app-groups: cgroup v2 can pick a node per app group…
        Assert.Equal(JsonValueKind.Null, StatePlatform(app).GetProperty("appExitNodesReason").ValueKind); // …so no reason
        Assert.Equal(LinuxPlatform.KernelSplitBlockReason, platform.AppBlockUnsupported); // plan refuse-app-block-on-linux #285: but the kernel split names no flow — the block gate names why the row cannot be enforced here
        Assert.True(platform.CurrentAppRoutes().IsEmpty);
        Assert.Null(app.Routing.MergeRules([new RoutingSettings.RuleRecord("a1", "app", "firefox", "gateway", "gw-1"), new RoutingSettings.RuleRecord("a2", "app", "org.telegram.desktop", "gateway", "gw-1")], setDefault: false, defaultRaw: null));
        Assert.Equal(["firefox", "org.telegram.desktop"], platform.CurrentAppRoutes().TunnelApps.Keys); // read fresh, not captured at wiring time
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Host_Wiring_Leaves_Apps_Null_On_A_Cgroup_V1_Host()
    {
        var platform = new LinuxPlatform { CgroupControllersFile = Path.Combine(_root, "missing", "cgroup.controllers") };
        var app = NewApp(platform);

        ClientHost.WireAppSplitTunnel(app, platform);

        Assert.Null(app.Apps); // → GET /api/apps keeps answering 404 (pinned by the apps-not-supported golden)
        Assert.False(StatePlatform(app).GetProperty("apps").GetBoolean());
        Assert.Equal(platform.AppSplitUnsupported, StatePlatform(app).GetProperty("appsReason").GetString()); // the App split segment's disabled reason
        Assert.Contains("cgroup v2", StatePlatform(app).GetProperty("appsReason").GetString());
        Assert.False(StatePlatform(app).GetProperty("appExitNodes").GetBoolean()); // plan traffic-rules-app-groups: no app list, no node per app…
        Assert.Equal(JsonValueKind.Null, StatePlatform(app).GetProperty("appExitNodesReason").ValueKind); // …and appsReason already says why
        Assert.Equal(platform.AppSplitUnsupported, platform.AppExitNodesUnsupported); // the platform names the same cgroup reason
        Assert.Equal(platform.AppSplitUnsupported, platform.AppBlockUnsupported); // plan refuse-app-block-on-linux #285: on cgroup v1 the block row keeps today's no-app-list gate reason
        Assert.True(platform.CurrentAppRoutes().IsEmpty);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private DesktopApp NewApp(LinuxPlatform platform)
    {
        var app = TestClientApp.Create(TempFile(), statsPath: TempFile(), routingPath: TempFile(), platform: platform, updateSettingsPath: TempFile(), connectionStatePath: TempFile());
        _apps.Add(app);
        return app;
    }

    private static JsonElement StatePlatform(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

    private string TempFile()
    {
        Directory.CreateDirectory(_root);
        return Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
    }

    private string DataDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(dir, "applications"));
        return dir;
    }

    private static void Entry(string dataDir, string relPath, string? name = "App", string type = "Application", string? exec = null, string? extra = null)
    {
        var body = "[Desktop Entry]\n" + $"Type={type}\n" + (name is null ? "" : $"Name={name}\n") + (exec is null ? "" : $"Exec={exec}\n") + (extra is null ? "" : extra + "\n");
        WriteFile(dataDir, relPath, body);
    }

    private static void WriteFile(string dataDir, string relPath, string content)
    {
        var path = Path.Combine(dataDir, "applications", relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
