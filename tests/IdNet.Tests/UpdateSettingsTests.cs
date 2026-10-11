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

    // ---- autoConnectOnce: the one-shot was-connected marker (plan client-auto-update task 12) ----------------------

    [Fact]
    public void Auto_Connect_Once_Absent_File_Has_Nothing_To_Consume()
    {
        var path = TempPath(); // never written — no pending update restart
        Assert.False(new UpdateSettings(path).AutoConnectOncePending);
        Assert.False(new UpdateSettings(path).ConsumeAutoConnectOnce());   // consuming nothing says no…
        Assert.False(File.Exists(path));                                   // …and creates no file doing it (the write only follows an actual consumption)
    }

    [Fact]
    public void Auto_Connect_Once_Marks_Persists_And_Consumes_Exactly_Once()
    {
        var path = TempPath();
        new UpdateSettings(path).MarkAutoConnectOnce(); // the update-triggered exit writes the marker BEFORE restarting itself…

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.True(doc.RootElement.GetProperty("autoConnectOnce").GetBoolean()); // …so it survives whatever the restart does to this process
        }

        var nextStart = new UpdateSettings(path);          // first start after the update…
        Assert.True(nextStart.ConsumeAutoConnectOnce());   // …consumes the marker (ClientHost auto-connects once)…
        Assert.False(nextStart.ConsumeAutoConnectOnce());  // …and a second consume on the same store says no.

        var secondStart = new UpdateSettings(path);        // SECOND start — fresh instance, what survived is cleared…
        Assert.False(secondStart.AutoConnectOncePending);  // …the in-memory read agrees…
        Assert.False(secondStart.ConsumeAutoConnectOnce()); // …and so does the consume: no auto-connect on replay.

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.False(doc.RootElement.GetProperty("autoConnectOnce").GetBoolean()); // cleared on disk too — one-shot across restarts, not just in memory
        }
    }

    [Fact]
    public void Auto_Connect_Once_Corrupt_File_Reads_As_Not_Set()
    {
        var path = TempPath();
        File.WriteAllText(path, "{ this is not json ]"); // same safe fallback as autoUpdate: garbage never schedules a connect
        Assert.False(new UpdateSettings(path).ConsumeAutoConnectOnce());
    }

    [Fact]
    public void Auto_Connect_Once_Setting_Auto_Update_Preserves_It()
    {
        var path = TempPath();
        new UpdateSettings(path).MarkAutoConnectOnce();
        new UpdateSettings(path).SetAutoUpdate(true); // the web toggle's write must not silently eat a pending one-shot marker (both keys persist together)

        var store = new UpdateSettings(path);
        Assert.True(store.AutoUpdate);
        Assert.True(store.ConsumeAutoConnectOnce()); // still standing after an unrelated save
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
