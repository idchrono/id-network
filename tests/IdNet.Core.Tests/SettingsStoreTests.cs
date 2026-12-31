using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using IdNet.Core.Logging;
using IdNet.Core.Settings;
using Xunit;

namespace IdNet.Tests;

/// <summary>The generic settings document (plan sqlite-storage-and-server-dashboard task 03): pinned on-disk shape
/// `{ "version": 1, "settings": { … } }`, load tolerance (missing/corrupt never bricks startup — corrupt bytes are moved to
/// `<path>.corrupt`, not destroyed), atomic tmp+move saves that carry unknown future keys verbatim, immediate persistence per
/// <c>Set</c> with a <c>Changed(key)</c> notification, and the first well-known setting: <c>logLevel</c> stored as the existing
/// `debug|info|warn|error` tokens with fallback to <see cref="IdNetLogging.DefaultLevel"/> on garbage.</summary>
public class SettingsStoreTests
{
    private static string TempPath() => Path.Combine(Directory.CreateTempSubdirectory("idnet-settings-").FullName, "settings.json");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Absent_File_Reads_As_Defaults_And_The_First_Save_Writes_The_Pinned_Shape()
    {
        var path = TempPath(); // never written — fresh machine
        var store = SettingsStore.Open(path);

        Assert.Equal(42, store.Get("nope", 42));                  // absent key → fallback
        Assert.Equal(IdNetLogging.DefaultLevel, store.LogLevel);   // no file yet → default level
        Assert.False(store.RecoveredFromCorruptFile);
        Assert.False(File.Exists(path + ".corrupt"));              // nothing was preserved because nothing was broken

        store.Set("x", true);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
        Assert.True(doc.RootElement.GetProperty("settings").GetProperty("x").GetBoolean());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Values_Round_Trip_Across_Reopen()
    {
        var path = TempPath();
        var first = SettingsStore.Open(path);
        first.Set("flag", false);                                   // false persists explicitly too, not just "truthy" values
        first.Set("count", 7);
        first.Set("name", "edge-ü");                                // non-ASCII survives
        first.Set("ratio", 1.25);
        first.Set("list", new[] { 1, 2, 3 });
        first.Set("nested", new Dictionary<string, string> { ["a"] = "b" });

        var second = SettingsStore.Open(path);                      // a fresh process reads what the old one wrote
        Assert.False(second.Get("flag", true));
        Assert.Equal(7, second.Get("count", 0));
        Assert.Equal("edge-ü", second.Get("name", ""));
        Assert.Equal(1.25, second.Get("ratio", 0.0));
        Assert.Equal([1, 2, 3], second.Get<int[]>("list", []));
        Assert.Equal("b", second.Get<Dictionary<string, string>>("nested", [])["a"]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Set_Persists_Atomic_And_A_Planted_Stale_Tmp_Survives_Unadopted()
    {
        var path = TempPath();
        File.WriteAllText(path + ".tmp", "{ half a write from a crashed run ]"); // stale temp (#442): the save never adopts it — the *.tmp reclaimer owns the debris

        var store = SettingsStore.Open(path);
        store.Set("logLevel", "info");

        using var doc = JsonDocument.Parse(File.ReadAllText(path)); // the live file is valid JSON right after Set
        Assert.Equal("info", doc.RootElement.GetProperty("settings").GetProperty("logLevel").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Corrupt_File_Falls_Back_To_Defaults_But_Its_Bytes_Are_Preserved_For_Forensics()
    {
        var path = TempPath();
        File.WriteAllBytes(path, [0xFF, .. Encoding.ASCII.GetBytes("not json at all")]); // garbage bytes: undecodable lead byte + non-JSON text — startup must survive either way

        var store = SettingsStore.Open(path);                       // no throw
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Equal(IdNetLogging.DefaultLevel, store.LogLevel);    // defaults in memory…
        Assert.Equal(7, store.Get("anything", 7));

        Assert.Equal(File.ReadAllBytes(path + ".corrupt"), [0xFF, .. Encoding.ASCII.GetBytes("not json at all")]); // the bad bytes were moved aside verbatim, not destroyed
        Assert.False(File.Exists(path));                            // "no file" reads as defaults too, so readers are unaffected

        store.Set("x", 1);                                          // the repair write lands cleanly next to the evidence
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, doc.RootElement.GetProperty("settings").GetProperty("x").GetInt32());
        Assert.Contains("not json at all", File.ReadAllText(path + ".corrupt")); // and the evidence is still there afterwards
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Permission_Denied_File_Falls_Back_To_Defaults_Instead_Of_Crashing_Startup()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "version": 1, "settings": { "logLevel": "error" } }""");
        DenyRead(path); // e.g. a settings file left owned by another account
        try
        {
            File.ReadAllText(path);
            return; // the OS still lets this process read it (running as root) — the denied read cannot be produced here
        }
        catch (UnauthorizedAccessException) { /* precondition holds: the read is refused */ }

        var store = SettingsStore.Open(path);                       // no throw
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Equal(IdNetLogging.DefaultLevel, store.LogLevel);    // defaults, not the unreadable "error"
        Assert.True(File.Exists(path + ".corrupt"));                // same path as corruption: the bytes are moved aside, not destroyed
    }

    private static void DenyRead(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny));
            info.SetAccessControl(acl);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Valid_Json_Of_The_Wrong_Shape_Counts_As_Corrupt()
    {
        var path = TempPath();
        File.WriteAllText(path, """[1, 2, 3]""");                  // parseable JSON, but a settings document must be an object

        var store = SettingsStore.Open(path);
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Equal(IdNetLogging.DefaultLevel, store.LogLevel);
        Assert.True(File.Exists(path + ".corrupt"));                // even shape corruption keeps its bytes — only OUR writes replace them
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Future_Keys_Survive_A_Rewrite_Verbatim()
    {
        var path = TempPath();                                      // a document written by a NEWER build, with keys this one ignores
        File.WriteAllText(path, """
            { "version": 9, "settings": { "logLevel": "warn", "future": { "deep": [1, "two", null, true] }, "goneNull": null } }
            """);

        var store = SettingsStore.Open(path);                       // version is NOT gated on: additive evolution means old readers still work
        Assert.Equal(LogLevel.Warn, store.LogLevel);                // known key reads fine…
        store.Set("mine", "added");                                 // …and the rewrite must not drop what it does not understand

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var settings = doc.RootElement.GetProperty("settings");
        Assert.Equal("added", settings.GetProperty("mine").GetString());
        Assert.True(JsonElement.DeepEquals(
            JsonDocument.Parse("""{ "deep": [1, "two", null, true] }""").RootElement,
            settings.GetProperty("future")));                       // nested arrays/strings/nulls/bools all intact
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("goneNull").ValueKind); // explicit JSON null survives too
        Assert.Equal(SettingsStore.CurrentVersion, doc.RootElement.GetProperty("version").GetInt32()); // our writer restamps its own version on save
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Changed_Fires_With_The_Key_After_The_Value_Is_On_Disk()
    {
        var path = TempPath();
        var store = SettingsStore.Open(path);
        var fired = new List<string>();
        var onDiskAtFireTime = new List<string?>();
        store.Changed += key =>
        {
            fired.Add(key);                                         // Set persists before firing: a listener may read the file right now
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            onDiskAtFireTime.Add(doc.RootElement.GetProperty("settings").GetProperty("logLevel").GetString());
        };

        store.Set("logLevel", "info");
        store.LogLevel = LogLevel.Debug;                            // the typed property goes through the same event path

        Assert.Equal(["logLevel", "logLevel"], fired);
        Assert.Equal(["info", "debug"], onDiskAtFireTime);          // each fire saw ITS OWN value already persisted
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LogLevel_Property_Round_Trips_As_Canonical_Tokens()
    {
        foreach (var (level, token) in new[]
                 {
                     (LogLevel.Debug, "debug"), (LogLevel.Info, "info"), (LogLevel.Warn, "warn"), (LogLevel.Error, "error"),
                 })
        {
            var path = TempPath();
            SettingsStore.Open(path).LogLevel = level;

            using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // stored as the existing lowercase token string, not an int
            {
                Assert.Equal(token, doc.RootElement.GetProperty("settings").GetProperty("logLevel").GetString());
            }

            Assert.Equal(level, SettingsStore.Open(path).LogLevel);  // …and reads back across a reopen
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LogLevel_Falls_Back_To_Default_On_Garbage_And_Wrong_Type_Values_Read_As_Fallback()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "version": 1, "settings": { "logLevel": "banana", "count": "not-a-number" } }""");

        var store = SettingsStore.Open(path);                       // no throw on either garbage value
        Assert.False(store.RecoveredFromCorruptFile);               // the document itself is healthy — only the values are junk
        Assert.Equal(IdNetLogging.DefaultLevel, store.LogLevel);    // unparseable token → default, never an exception, never a guess
        Assert.Equal(5, store.Get("count", 5));                     // wrong-typed value → fallback too

        store.LogLevel = LogLevel.Error;                            // the setter overwrites the junk with the canonical token
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("error", doc.RootElement.GetProperty("settings").GetProperty("logLevel").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Saved_Settings_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var path = TempPath();
        var store = SettingsStore.Open(path);
        store.Set("x", true); // immediate persistence per Set
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, not the umask's 0644
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_Settings_Keys_Round_Trip_Across_Reopen()
    {
        // Spec #236 task 02: the Web settings cards persist through these pinned keys — the file shape is the contract
        // between "saved" and "effective after restart", so the exact key names and JSON types are pinned here.
        var path = TempPath();
        Assert.Equal("webHost", SettingsStore.WebHostKey);
        Assert.Equal("publicIpPin", SettingsStore.PublicIpPinKey);
        Assert.Equal("trustProxy", SettingsStore.TrustProxyKey);

        var first = SettingsStore.Open(path);
        first.Set(SettingsStore.WebHostKey, "0.0.0.0");
        first.Set(SettingsStore.PublicIpPinKey, "203.0.113.9");
        first.Set(SettingsStore.TrustProxyKey, new[] { "10.0.0.0/24", "127.0.0.1" });

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            var s = doc.RootElement.GetProperty("settings");
            Assert.Equal("0.0.0.0", s.GetProperty("webHost").GetString());
            Assert.Equal(JsonValueKind.Array, s.GetProperty("trustProxy").ValueKind); // a JSON array of strings, not a CSV blob
        }

        var second = SettingsStore.Open(path);
        Assert.Equal("0.0.0.0", second.Get<string?>(SettingsStore.WebHostKey, null));
        Assert.Equal("203.0.113.9", second.Get<string?>(SettingsStore.PublicIpPinKey, null));
        Assert.Equal(["10.0.0.0/24", "127.0.0.1"], second.Get<string[]?>(SettingsStore.TrustProxyKey, null)!);

        second.Set(SettingsStore.TrustProxyKey, Array.Empty<string>()); // clearing the list persists as an EMPTY array…
        Assert.Empty(SettingsStore.Open(path).Get<string[]?>(SettingsStore.TrustProxyKey, null)!);

        second.Set<string?>(SettingsStore.PublicIpPinKey, null); // …and clearing a string setting stores an explicit null → reads back unset
        Assert.Null(SettingsStore.Open(path).Get<string?>(SettingsStore.PublicIpPinKey, null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Built_In_Tls_Keys_Round_Trip_As_A_Boolean_And_Two_Path_Strings()
    {
        // Spec #640: the built-in admin TLS settings — `tls.enabled` (a JSON boolean, restart-applied like webHost)
        // and the two PEM path keys. The exact names + JSON types are the contract between "saved" and "effective
        // after restart", pinned here like the #236 keys above.
        Assert.Equal("tls.enabled", SettingsStore.TlsEnabledKey);
        Assert.Equal("tls.certPath", SettingsStore.TlsCertPathKey);
        Assert.Equal("tls.keyPath", SettingsStore.TlsKeyPathKey);

        var path = TempPath();
        var first = SettingsStore.Open(path);
        first.Set(SettingsStore.TlsEnabledKey, true);
        first.Set(SettingsStore.TlsCertPathKey, "/etc/idnet/admin.crt");
        first.Set(SettingsStore.TlsKeyPathKey, "/etc/idnet/admin.key");

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            var s = doc.RootElement.GetProperty("settings");
            Assert.Equal(JsonValueKind.True, s.GetProperty("tls.enabled").ValueKind); // a boolean, not a string token
            Assert.Equal("/etc/idnet/admin.crt", s.GetProperty("tls.certPath").GetString());
            Assert.Equal("/etc/idnet/admin.key", s.GetProperty("tls.keyPath").GetString());
        }

        var second = SettingsStore.Open(path);
        Assert.True(second.Get(SettingsStore.TlsEnabledKey, false));
        Assert.Equal("/etc/idnet/admin.crt", second.Get<string?>(SettingsStore.TlsCertPathKey, null));
        Assert.Equal("/etc/idnet/admin.key", second.Get<string?>(SettingsStore.TlsKeyPathKey, null));

        // Absent reads as off — the default the fail-closed startup validation hangs off (today's plain-http behavior).
        Assert.False(SettingsStore.Open(TempPath()).Get(SettingsStore.TlsEnabledKey, false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retired_Downloads_Keys_Are_Forgotten_And_Dropped_On_The_Next_Save()
    {
        // Spec #461: the server no longer hosts client downloads — a settings.json written before keeps downloadsEnabled /
        // downloadsDir / publicDownloadsUrl. Boot forgets them (in memory, no write of its own), and the next save drops them.
        var path = TempPath();
        File.WriteAllText(path, """{"settings":{"webHost":"0.0.0.0","downloadsEnabled":true,"downloadsDir":"/srv/dl","publicDownloadsUrl":"https://x.example/downloads/"}}""");
        Assert.Equal(["downloadsEnabled", "downloadsDir", "publicDownloadsUrl"], SettingsStore.RetiredServerKeys);

        var store = SettingsStore.Open(path);
        var changed = 0;
        store.Changed += _ => changed++;
        var before = File.ReadAllText(path);
        foreach (var key in SettingsStore.RetiredServerKeys)
        {
            Assert.True(store.Forget(key));
        }

        Assert.False(store.Forget("downloadsDir")); // already gone — nothing to forget
        Assert.Equal(before, File.ReadAllText(path)); // forgetting writes nothing by itself…
        Assert.Equal(0, changed);                      // …and raises no change

        store.Set(SettingsStore.WebHostKey, "127.0.0.1"); // the next save…
        var after = File.ReadAllText(path);
        foreach (var key in SettingsStore.RetiredServerKeys)
        {
            Assert.DoesNotContain(key, after, StringComparison.Ordinal); // …drops every retired key
        }

        Assert.Equal("127.0.0.1", SettingsStore.Open(path).Get<string?>(SettingsStore.WebHostKey, null));
    }
}
