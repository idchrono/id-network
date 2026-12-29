using System.Text.Json;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The connection-state.json store (plan client-desired-state-reconnect): default NOTHING-desired everywhere,
/// atomic + 0600 writes like its siblings, corrupt-file safe fallback with a repairing next save, and unknown extra keys
/// tolerated — the DesktopApp wiring that reads/writes it through connect/disconnect/delete is asserted in
/// DesiredConnectionStateTests.</summary>
public class ConnectionStateStoreTests
{
    private static string TempPath() => Path.Combine(Directory.CreateTempSubdirectory("idnet-conn-state-").FullName, "connection-state.json");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Absent_File_Defaults_To_Nothing_Desired()
    {
        var path = TempPath(); // never written — fresh machine: a restarted client stays idle
        var store = new ConnectionStateStore(path);
        Assert.False(store.ConnectOnStart);
        Assert.Null(store.ProfileId);
        Assert.Equal("connection-state.json", Path.GetFileName(ConnectionStateStore.DefaultPath)); // the plan's file name, resolved through ConfigPaths like every sibling store
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MarkConnected_Persists_The_Plan_Shape_At_0600_And_Round_Trips()
    {
        var path = TempPath();
        new ConnectionStateStore(path).MarkConnected("profile-1"); // the request-time intent write — must be ON DISK before any restart can kill this process

        using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // valid JSON, the plan's shape: { "connectOnStart": true, "profileId": "profile-1" }
        {
            Assert.True(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
            Assert.Equal("profile-1", doc.RootElement.GetProperty("profileId").GetString());
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // the conventional 0600 of UpdateSettings
        }

        var fresh = new ConnectionStateStore(path); // a fresh instance (the restarted process) reads what was written
        Assert.True(fresh.ConnectOnStart);
        Assert.Equal("profile-1", fresh.ProfileId);

        new ConnectionStateStore(path).MarkConnected("profile-2"); // a later connect overwrites the whole desire — one desire, always
        var second = new ConnectionStateStore(path);
        Assert.True(second.ConnectOnStart);
        Assert.Equal("profile-2", second.ProfileId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_Resets_Both_Keys_And_Persists_The_Shape()
    {
        var path = TempPath();
        new ConnectionStateStore(path).MarkConnected("profile-1");
        new ConnectionStateStore(path).Clear(); // the explicit-disconnect path: the desire is gone for the NEXT start…

        var fresh = new ConnectionStateStore(path); // …provable by a fresh instance…
        Assert.False(fresh.ConnectOnStart);
        Assert.Null(fresh.ProfileId);

        using (var doc = JsonDocument.Parse(File.ReadAllText(path))) // …and by the raw file, which carries the shape (cleared ≠ deleted — an old-with-extras file stays a valid JSON object)
        {
            Assert.False(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("profileId").ValueKind);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Corrupt_File_Falls_Back_To_Defaults_And_The_Next_Save_Repairs_It()
    {
        // Documented behaviour: a corrupt/unreadable file reads as NOTHING desired (a starter must never fire over garbage), and the next save rewrites valid JSON over it.
        var path = TempPath();
        File.WriteAllText(path, "{ this is not json ]");

        var store = new ConnectionStateStore(path);
        Assert.False(store.ConnectOnStart);
        Assert.Null(store.ProfileId);

        store.MarkConnected("profile-1"); // the repair write: memory was authoritative, disk gets a fresh valid file
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.True(doc.RootElement.GetProperty("connectOnStart").GetBoolean());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Extra_Keys_Load_Fine()
    {
        var path = TempPath();
        File.WriteAllText(path, """{ "connectOnStart": true, "profileId": "p1", "futureField": 7 }"""); // a later build's key must not break this one's read
        var store = new ConnectionStateStore(path);
        Assert.True(store.ConnectOnStart);
        Assert.Equal("p1", store.ProfileId);
    }
}
