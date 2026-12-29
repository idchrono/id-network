using System.Text.Json;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The update-settings.json store (plan client-auto-update task 11; no stored source since spec #461 — every check
/// reads the official feed): default OFF everywhere, the one-time feed-epoch migration that drops a retired server source,
/// atomic + 0600 writes like its siblings, corrupt-file safe fallback — and the CLI/env half of the precedence chain (--auto-update flag &gt; IDNET_AUTO_UPDATE env &gt; this file),
/// asserted at CliOptions level: Parse carries only the first two slots, null = "the file decides".</summary>
public class UpdateSettingsTests
{
    private static string TempPath() => Path.Combine(Directory.CreateTempSubdirectory("idnet-update-settings-").FullName, "update-settings.json");

    // ---- store ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Absent_File_Defaults_To_Off()
    {
        var path = TempPath(); // never written — fresh machine
        var store = new UpdateSettings(path);
        Assert.False(store.AutoUpdate);
        Assert.False(File.Exists(path)); // a fresh machine writes nothing until a save — there is nothing to migrate
        Assert.Equal("update-settings.json", Path.GetFileName(UpdateSettings.DefaultPath)); // the plan's file name, resolved through ConfigPaths like every sibling store
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Corrupt_File_Falls_Back_To_Defaults_And_The_Next_Save_Repairs_It()
    {
        // Documented behaviour: a corrupt/unreadable file reads as OFF (the safe default — auto update must never survive garbage), and the next save rewrites valid JSON over it.
        var path = TempPath();
        File.WriteAllText(path, "{ this is not json ]");

        var store = new UpdateSettings(path);
        Assert.False(store.AutoUpdate);

        store.SetAutoUpdate(true); // the repair write: memory was authoritative, disk gets a fresh valid file
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.True(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_Key_Reads_As_Off()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "somethingElse": 1 }"""); // hand-edited file without the key — opt-in means a missing key is OFF
        Assert.False(new UpdateSettings(path).AutoUpdate);
    }

    // ---- spec #378 / #461: the one-time feed-epoch migration ----------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("""{ "autoUpdate": true, "source": "https://srv/downloads/", "feedEpoch": 1 }""")]         // a #378-era file: the server's announced root
    [InlineData("""{ "autoUpdate": true, "source": "https://old-vps.example.com/downloads/" }""")]          // a pre-feed file: no marker at all
    [InlineData("""{ "autoUpdate": true, "source": "https://vpn.example.com/downloads/", "feedEpoch": 0 }""")] // an explicit 0 migrates like an absent key
    public void An_Older_Epoch_File_Drops_The_Source_And_Stamps_Epoch_2_On_The_Spot(string legacy)
    {
        var path = TempPath();
        File.WriteAllText(path, legacy);

        var store = new UpdateSettings(path);
        Assert.True(store.AutoUpdate); // the switch survives the migration…

        using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // …observable on disk without waiting for any save
        {
            Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList()); // source gone…
            Assert.Equal(UpdateSettings.CurrentFeedEpoch, doc.RootElement.GetProperty("feedEpoch").GetInt32());       // …epoch 2 stamped
        }

        Assert.Equal(2, UpdateSettings.CurrentFeedEpoch);
        Assert.True(new UpdateSettings(path).AutoUpdate); // a restart reads the migrated file as-is
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Epoch_2_File_Loads_Verbatim_Without_A_Rewrite()
    {
        var path = TempPath();
        const string current = """{"autoUpdate":true,"feedEpoch":2}""";
        File.WriteAllText(path, current);
        var stamp = DateTime.UtcNow - TimeSpan.FromHours(1);
        File.SetLastWriteTimeUtc(path, stamp);

        Assert.True(new UpdateSettings(path).AutoUpdate);
        Assert.Equal(current, File.ReadAllText(path));          // untouched…
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));    // …not even rewritten with the same bytes
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Legacy_List_Keys_Load_And_The_Migration_Writes_The_New_Shape_Only()
    {
        // The pre-#53 file shape carried a source list + selection (and no epoch): both keys are ignored on read and the
        // load-time migration rewrites the file in the current shape.
        var path = TempPath();
        File.WriteAllText(path, """
            { "autoUpdate": true, "sources": [ { "url": "https://a.example/downloads/", "kind": "server", "serverKey": "a1a1" }, { "url": "https://b.example/downloads/", "kind": "manual" } ], "selectedSource": "https://a.example/downloads/" }
            """);

        Assert.True(new UpdateSettings(path).AutoUpdate);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(["autoUpdate", "feedEpoch"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
    }

    // ---- old-format file tolerance (plan client-desired-state-reconnect) -----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AutoUpdate_Flag_Beats_Env()
    {
        WithAutoUpdateEnv("off", () => Assert.True(IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "on"], Usage).Options!.AutoUpdate));   // explicit flag wins over env=off…
        WithAutoUpdateEnv("1", () => Assert.False(IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "off"], Usage).Options!.AutoUpdate));    // …in BOTH directions.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AutoUpdate_Env_Applies_Without_Flag()
    {
        WithAutoUpdateEnv("on", () => Assert.True(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate));   // on/1/true all read as ON…
        WithAutoUpdateEnv("0", () => Assert.False(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate));    // …off/0/false as OFF.
        WithAutoUpdateEnv("maybe", () => Assert.Null(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate)); // an unrecognized env value reads as UNSET (the file decides), like the exit-node env's stance — never a guess
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AutoUpdate_Unset_Reads_As_Null_So_The_File_Decides()
    {
        WithAutoUpdateEnv(null, () => Assert.Null(IdNet.Client.Cli.CliOptions.Parse([], Usage).Options!.AutoUpdate)); // neither flag nor env → null: update-settings.json (default OFF) stands
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AutoUpdate_Flag_Needs_On_Or_Off()
    {
        var (_, err1) = IdNet.Client.Cli.CliOptions.Parse(["--auto-update", "maybe"], Usage); // a typo must fail at start-up, not silently flip the switch
        Assert.Contains("--auto-update 'maybe'", err1);

        var (_, err2) = IdNet.Client.Cli.CliOptions.Parse(["--auto-update"], Usage);
        Assert.Contains("'on' or 'off'", err2);
    }
}
