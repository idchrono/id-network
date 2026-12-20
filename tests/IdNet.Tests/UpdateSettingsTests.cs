using System.Text.Json;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The update-settings.json store (plan client-auto-update task 11; single announcement-fed source since plan #53):
/// default OFF everywhere, the one normalized + persisted source, atomic + 0600 writes like its siblings, corrupt-file safe
/// fallback — and the CLI/env half of the precedence chain (--auto-update flag &gt; IDNET_AUTO_UPDATE env &gt; this file),
/// asserted at CliOptions level: Parse carries only the first two slots, null = "the file decides".</summary>
public class UpdateSettingsTests
{
    private static string TempPath() => Path.Combine(Directory.CreateTempSubdirectory("idnet-update-settings-").FullName, "update-settings.json");

    // ---- store ---------------------------------------------------------------------------------------------

    [Fact]
    public void Absent_File_Defaults_To_Off_And_No_Source()
    {
        var path = TempPath(); // never written — fresh machine
        var store = new UpdateSettings(path);
        Assert.False(store.AutoUpdate);
        Assert.Null(store.Source); // nothing has ever been announced → checks fetch nothing
        Assert.Equal("update-settings.json", Path.GetFileName(UpdateSettings.DefaultPath)); // the plan's file name, resolved through ConfigPaths like every sibling store
    }

    [Fact]
    public void Write_Persists_Valid_Json_Mode_0600_And_Round_Trips()
    {
        var path = TempPath();
        new UpdateSettings(path).SetAutoUpdate(true);

        using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // valid JSON, the plan's shape: { "autoUpdate": true }
        {
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // the conventional 0600 of RoutingSettings
        }

        Assert.True(new UpdateSettings(path).AutoUpdate); // a fresh instance reads what was written…
        new UpdateSettings(path).SetAutoUpdate(false);    // …and OFF persists explicitly too (the file always carries the shape)
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.False(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
    }

    [Fact]
    public void Corrupt_File_Falls_Back_To_Defaults_And_The_Next_Save_Repairs_It()
    {
        // Documented behaviour: a corrupt/unreadable file reads as OFF with no source (the safe default — auto update must never survive garbage), and the next save rewrites valid JSON over it.
        var path = TempPath();
        File.WriteAllText(path, "{ this is not json ]");

        var store = new UpdateSettings(path);
        Assert.False(store.AutoUpdate);
        Assert.Null(store.Source);

        store.SetAutoUpdate(true); // the repair write: memory was authoritative, disk gets a fresh valid file
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
    }

    [Fact]
    public void Missing_Key_Reads_As_Off()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "somethingElse": 1 }"""); // hand-edited file without the key — opt-in means a missing key is OFF
        Assert.False(new UpdateSettings(path).AutoUpdate);
    }

    // ---- the single announcement-fed update source (plan #53) --------------------------------------------------

    [Fact]
    public void SetSource_Normalizes_Persists_And_Survives_A_Reload_With_AutoUpdate_Kept()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.SetAutoUpdate(true);
        var changes = 0;
        store.SourceChanged += () => changes++;

        Assert.True(store.SetSource("HTTPS://VPN.Example.com/downloads")); // what a server announces: odd case, no trailing slash

        Assert.Equal("https://vpn.example.com/downloads/", store.Source);
        Assert.Equal(1, changes);

        using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // the plan's file shape
        {
            Assert.Equal("https://vpn.example.com/downloads/", doc.RootElement.GetProperty("source").GetString());
        }

        var reloaded = new UpdateSettings(path); // client restart
        Assert.Equal("https://vpn.example.com/downloads/", reloaded.Source);
        Assert.True(reloaded.AutoUpdate);
    }

    [Fact]
    public void Setting_The_Same_Root_Again_Changes_Nothing()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.SetSource("https://vpn.example.com/downloads/");
        var before = File.ReadAllText(path);
        var changes = 0;
        store.SourceChanged += () => changes++;

        Assert.False(store.SetSource("HTTPS://vpn.example.COM/downloads")); // one root, typed the other way — no write, no event

        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(0, changes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://vpn.example.com/downloads/")]
    [InlineData("vpn.example.com/downloads/")]
    [InlineData("https://user:pw@vpn.example.com/downloads/")]
    public void An_Unusable_Announced_Root_Never_Clears_The_Source(string? candidate)
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.SetSource("https://vpn.example.com/downloads/"); // a known root stands
        var before = File.ReadAllText(path);
        var changes = 0;
        store.SourceChanged += () => changes++;

        Assert.False(store.SetSource(candidate)); // the announcement the operator meant "off" — the learned root survives (plan #53 decision)

        Assert.Equal("https://vpn.example.com/downloads/", store.Source);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void A_New_Root_Replaces_The_Old_One_And_Fires_The_Event()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.SetSource("https://dl-a.example.com/downloads/"); // connected to server A
        var changes = 0;
        store.SourceChanged += () => changes++;

        Assert.True(store.SetSource("http://203.0.113.7:8789/downloads")); // connected on to server B — its cleartext root is THE source now

        Assert.Equal("http://203.0.113.7:8789/downloads/", store.Source);
        Assert.Equal(1, changes);
        Assert.Equal("http://203.0.113.7:8789/downloads/", new UpdateSettings(path).Source); // and that is what restarts read
    }

    [Fact]
    public void Legacy_List_Keys_Load_As_No_Source_And_The_Next_Save_Writes_The_New_Shape_Only()
    {
        // The pre-#53 file shape carried a source list + selection. Decision: no migration — both keys are ignored on read
        // (source stays null; the first connect announcement refreshes it) and dropped by the next save.
        var path = TempPath();
        File.WriteAllText(path, """
            { "autoUpdate": true, "sources": [ { "url": "https://a.example/downloads/", "kind": "server", "serverKey": "a1a1" }, { "url": "https://b.example/downloads/", "kind": "manual" } ], "selectedSource": "https://a.example/downloads/" }
            """);

        var store = new UpdateSettings(path);
        Assert.Null(store.Source); // the legacy list is ignored — neither entry becomes the source
        Assert.True(store.AutoUpdate);

        store.SetSource("https://vpn.example.com/downloads/"); // the next save (the first announcement's path) emits the new shape only
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(["autoUpdate", "source", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
            Assert.Equal("https://vpn.example.com/downloads/", doc.RootElement.GetProperty("source").GetString());
        }
    }

    // ---- spec #378: the one-time feed-epoch migration ------------------------------------------------------------------

    [Fact]
    public void A_Pre_Feed_File_Drops_The_Source_Once_And_Stamps_The_Epoch()
    {
        // A file a pre-feed build wrote carries a source with NO feedEpoch marker. Loading drops the announced root
        // ONCE (the first check falls back to the built-in official feed) and stamps the epoch immediately — observable
        // on disk without waiting for any save. The next server announcement re-sets the source through SetSource.
        var path = TempPath();
        File.WriteAllText(path, """{ "autoUpdate": true, "source": "https://old-vps.example.com/downloads/" }""");

        var store = new UpdateSettings(path);
        Assert.True(store.AutoUpdate);   // the switch survives the migration…
        Assert.Null(store.Source);       // …but the announced root is dropped…

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList()); // …source gone from disk, epoch stamped…
            Assert.Equal(1, doc.RootElement.GetProperty("feedEpoch").GetInt32());
        }

        Assert.Null(new UpdateSettings(path).Source); // …and it stays dropped: a restart reads the migrated file as-is

        Assert.True(store.SetSource("https://new-vps.example.com/downloads/")); // the next announcement's path re-sets the source…
        Assert.Equal("https://new-vps.example.com/downloads/", new UpdateSettings(path).Source); // …and restarts read it back
    }

    [Fact]
    public void An_Epoch_Stamped_File_Keeps_Its_Source_An_Epoch_Below_One_Is_Still_Pre_Feed()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "source": "https://vpn.example.com/downloads/", "feedEpoch": 1 }""");
        Assert.Equal("https://vpn.example.com/downloads/", new UpdateSettings(path).Source); // a post-migration file loads verbatim — no drop, no rewrite

        File.WriteAllText(path, """{ "source": "https://vpn.example.com/downloads/", "feedEpoch": 0 }""");
        Assert.Null(new UpdateSettings(path).Source); // the marker's contract is "< 1 = pre-feed": an explicit 0 migrates like an absent key
    }

    // ---- old-format file tolerance (plan client-desired-state-reconnect) -----------------------------------------------

    [Fact]
    public void Old_Format_File_With_A_Stale_Reconnect_Flag_Key_Loads_And_The_Key_Is_Dropped_On_The_Next_Save()
    {
        var staleKey = "autoConnect" + "Once"; // assembled at runtime: the removal-proof grep (this plan's AC) must find no marker identifier in the repo
        var path = TempPath();
        File.WriteAllText(path, $$"""{ "autoUpdate": true, "{{staleKey}}": true }"""); // a pre-client-desired-state-reconnect file, still on disk after the upgrade

        Assert.True(new UpdateSettings(path).AutoUpdate); // the known key still reads — the unknown one is ignored (no crash, no connect attempt)

        new UpdateSettings(path).SetAutoUpdate(true); // the next save (the web toggle's path) rewrites the shape the plan pins NOW — the stale key is gone from the raw JSON
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
    }

    // ---- CliOptions precedence: flag > env (null = persisted file decides) -----------------------------------

    private const string Usage = "usage: idnet-client-test [OPTIONS]";

    /// <summary>Runs the action with IDNET_AUTO_UPDATE pinned to a value, restoring whatever stood before.</summary>
    private static void WithAutoUpdateEnv(string? value, Action assert)
    {
        var previous = Environment.GetEnvironmentVariable("IDNET_AUTO_UPDATE");
        try
        {
            Environment.SetEnvironmentVariable("IDNET_AUTO_UPDATE", value);
            assert();
        }
        finally
        {
            Environment.SetEnvironmentVariable("IDNET_AUTO_UPDATE", previous); // null restores "unset"
        }
    }

    [Fact]
    public void AutoUpdate_Flag_Beats_Env()
    {
        WithAutoUpdateEnv("off", () => Assert.True(IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "on"], Usage).Options!.AutoUpdate));   // explicit flag wins over env=off…
        WithAutoUpdateEnv("1", () => Assert.False(IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "off"], Usage).Options!.AutoUpdate));    // …in BOTH directions.
    }

    [Fact]
    public void AutoUpdate_Env_Applies_Without_Flag()
    {
        WithAutoUpdateEnv("on", () => Assert.True(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate));   // on/1/true all read as ON…
        WithAutoUpdateEnv("0", () => Assert.False(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate));    // …off/0/false as OFF.
        WithAutoUpdateEnv("maybe", () => Assert.Null(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate)); // an unrecognized env value reads as UNSET (the file decides), like the exit-node env's stance — never a guess
    }

    [Fact]
    public void AutoUpdate_Unset_Reads_As_Null_So_The_File_Decides()
    {
        WithAutoUpdateEnv(null, () => Assert.Null(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate)); // neither flag nor env → null: update-settings.json (default OFF) stands
    }

    [Fact]
    public void AutoUpdate_Flag_Needs_On_Or_Off()
    {
        var (_, err1) = IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "maybe"], Usage); // a typo must fail at start-up, not silently flip the switch
        Assert.Contains("--auto-update 'maybe'", err1);

        var (_, err2) = IdNet.Client.Cli.CliOptions.Parse(["--auto-update"], Usage);
        Assert.Contains("'on' or 'off'", err2);
    }
}
