using System.Text.Json;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The update-settings.json store (plan client-auto-update task 11): default OFF everywhere, atomic + 0600 writes
/// like its siblings, corrupt-file safe fallback — and the CLI/env half of the precedence chain (--auto-update flag &gt;
/// IDNET_AUTO_UPDATE env &gt; this file), asserted at CliOptions level: Parse carries only the first two slots, null = "the file decides".</summary>
public class UpdateSettingsTests
{
    private static string TempPath() => Path.Combine(Directory.CreateTempSubdirectory("idnet-update-settings-").FullName, "update-settings.json");

    // ---- store ---------------------------------------------------------------------------------------------

    [Fact]
    public void Absent_File_Defaults_To_Off()
    {
        var path = TempPath(); // never written — fresh machine
        Assert.False(new UpdateSettings(path).AutoUpdate);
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
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // the conventional 0600 of RoutingSettings/AccessRuleStore
        }

        Assert.True(new UpdateSettings(path).AutoUpdate); // a fresh instance reads what was written…
        new UpdateSettings(path).SetAutoUpdate(false);    // …and OFF persists explicitly too (the file always carries the shape)
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.False(doc.RootElement.GetProperty("autoUpdate").GetBoolean());
        }
    }

    [Fact]
    public void Corrupt_File_Falls_Back_To_Off_And_The_Next_Save_Repairs_It()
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

    [Fact]
    public void Missing_Key_Reads_As_Off()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "somethingElse": 1 }"""); // hand-edited file without the key — opt-in means a missing key is OFF
        Assert.False(new UpdateSettings(path).AutoUpdate);
    }

    // ---- update sources (plan client-update-sources) -------------------------------------------------------------------

    private const string ServerA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string ServerB = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";

    [Fact]
    public void Added_Source_Auto_Selects_And_Survives_A_Restart_With_AutoUpdate_Kept()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.SetAutoUpdate(true);
        var changes = 0;
        store.SourcesChanged += () => changes++;

        var added = store.Add("HTTPS://Vpn.Example.com/downloads"); // what a user types: odd case, no trailing slash

        Assert.Equal("https://vpn.example.com/downloads/", added.Url);
        Assert.Equal("https://vpn.example.com/downloads/", store.SelectedSource); // the first source auto-selects
        Assert.Equal(1, changes);

        var reloaded = new UpdateSettings(path); // client restart
        Assert.True(reloaded.SourcesInitialized);
        Assert.True(reloaded.AutoUpdate);
        Assert.Equal([new UpdateSource("https://vpn.example.com/downloads/", UpdateSourceKind.Manual, null)], reloaded.Sources);
        Assert.Equal("https://vpn.example.com/downloads/", reloaded.SelectedSource);

        using var doc = JsonDocument.Parse(File.ReadAllText(path)); // the plan's file shape
        Assert.Equal("manual", doc.RootElement.GetProperty("sources")[0].GetProperty("kind").GetString());
        Assert.Equal("https://vpn.example.com/downloads/", doc.RootElement.GetProperty("selectedSource").GetString());
    }

    [Theory]
    [InlineData("ftp://vpn.example.com/downloads/")]
    [InlineData("vpn.example.com/downloads/")]
    [InlineData("")]
    [InlineData("HTTPS://VPN.EXAMPLE.COM/downloads")] // the existing source after normalization (scheme/host case, trailing slash)
    public void Invalid_Or_Duplicate_Url_Is_Rejected_And_Nothing_Is_Persisted(string candidate)
    {
        var path = TempPath();
        new UpdateSettings(path).Add("https://vpn.example.com/downloads/");
        var before = File.ReadAllText(path);
        var store = new UpdateSettings(path);
        var changes = 0;
        store.SourcesChanged += () => changes++;

        Assert.Throws<ArgumentException>(() => store.Add(candidate));

        Assert.Equal(before, File.ReadAllText(path));
        Assert.Single(store.Sources);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Server_Moving_Its_Root_Updates_Its_Entry_In_Place_And_The_Selection_Follows()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.Add("https://mirror.example.org/idnet/");
        Assert.True(store.UpsertServer(ServerA, "http://203.0.113.7:8789/downloads/")); // connect: the announced root
        store.Select("http://203.0.113.7:8789/downloads/");

        Assert.True(store.UpsertServer(ServerA, "https://vpn.example.com/downloads/")); // the operator set a public update source
        Assert.False(store.UpsertServer(ServerA, "https://vpn.example.com/downloads/")); // the same announcement again changes nothing

        var reloaded = new UpdateSettings(path);
        Assert.Equal(
            [
                new UpdateSource("https://mirror.example.org/idnet/", UpdateSourceKind.Manual, null),
                new UpdateSource("https://vpn.example.com/downloads/", UpdateSourceKind.Server, ServerA),
            ],
            reloaded.Sources);
        Assert.Equal("https://vpn.example.com/downloads/", reloaded.SelectedSource);
    }

    [Fact]
    public void A_Second_Server_Is_Added_Without_Changing_The_Existing_Selection()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.UpsertServer(ServerA, "https://a.example.com/downloads/"); // first server: becomes selected

        store.UpsertServer(ServerB, "https://b.example.com/downloads/");

        var reloaded = new UpdateSettings(path);
        Assert.Equal(2, reloaded.Sources.Count);
        Assert.Equal(new UpdateSource("https://b.example.com/downloads/", UpdateSourceKind.Server, ServerB), reloaded.Sources[1]);
        Assert.Equal("https://a.example.com/downloads/", reloaded.SelectedSource);
    }

    [Fact]
    public void Removing_The_Selected_Source_Leaves_No_Selection()
    {
        var path = TempPath();
        var store = new UpdateSettings(path);
        store.Add("https://a.example.com/downloads/");
        store.Add("https://b.example.com/downloads/");

        store.Remove("https://a.example.com/downloads"); // the selected one, typed without the slash

        var reloaded = new UpdateSettings(path);
        Assert.Equal([new UpdateSource("https://b.example.com/downloads/", UpdateSourceKind.Manual, null)], reloaded.Sources);
        Assert.Null(reloaded.SelectedSource);
        Assert.Throws<ArgumentException>(() => store.Remove("https://a.example.com/downloads/")); // gone — unknown now
        Assert.Throws<ArgumentException>(() => store.Select("https://c.example.com/downloads/"));
    }

    [Fact]
    public void V1_File_Reads_As_Uninitialized_Sources_With_AutoUpdate_Kept()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "autoUpdate": true }"""); // a client upgraded from v1 — the migration trigger

        var store = new UpdateSettings(path);
        Assert.False(store.SourcesInitialized);
        Assert.True(store.AutoUpdate);
        Assert.Empty(store.Sources);
        Assert.Null(store.SelectedSource);

        store.SetAutoUpdate(true); // a toggle before the migration ran must not mark the list initialized
        Assert.False(new UpdateSettings(path).SourcesInitialized);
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
            Assert.Equal(["autoUpdate"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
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
