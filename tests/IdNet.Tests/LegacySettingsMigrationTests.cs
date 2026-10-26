using System.Text.Json;
using IdNet.Client.Droid;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one-time SharedPreferences → shared-stores move (plan android-web-ui-parity task 06) driven through
/// the dictionary seam — every run lands in its own throwaway config dir, so nothing here touches a real profile.</summary>
public sealed class LegacySettingsMigrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-legacy-mig-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* leftover watcher handles on Windows */ }
    }

    // ---- happy path -------------------------------------------------------------------------------------------

    [Fact]
    public void Happy_Path_Every_Section_Lands_With_Identical_Values()
    {
        var legacyProfiles = new List<LegacyProfile>
        {
            new() { Name = "home", Host = "home.example", TcpPort = 7443, UdpPort = 7443, PskHex = "aa11", NodeKeyHex = "bb22", ClientId = "c-home", Network = "n1", DeviceName = "pixel" },
            new() { Name = "work", Host = "work.example", TcpPort = 8443, UdpPort = 9443, PskHex = "cc33", NodeKeyHex = "dd44", ClientId = "c-work", Network = "n2", DeviceName = "" },
        };
        var rules = new List<PeerAccessRule>
        {
            new("rule-1", "abcd1234", PeerAccessAction.Block, [new PortRange(22, 22)]),
            new("rule-2", "*", PeerAccessAction.Allow),
        };
        var forwards = new List<PortForwardRule>
        {
            new("fwd-1", 9001, "192.168.1.50", 22),
            new("fwd-2", 9002, "10.0.0.9", 8080),
        };
        var prefs = FullLegacyPrefs(legacyProfiles, activeIndex: 1, rules, forwards);

        var result = Run(prefs, out var logs, clearPrefsOnSuccess: true);

        Assert.True(result.Succeeded);
        Assert.Equal(["profiles", "routing", "access-rules", "port-forwards"], result.Migrated);
        Assert.Empty(result.SkippedCorruptSections);
        Assert.True(result.ClearedLegacyPrefs);
        Assert.Empty(prefs.Values); // the old file is gone only after everything wrote OK… and never before

        // profiles.json: fields identical, fresh ids, the ACTIVE INDEX became the active id (profile #2 = "work").
        var (profiles, activeId) = ProfileStore.Load(Path.Combine(_dir, "profiles.json"));
        Assert.Equal(2, profiles.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.NotEmpty(profiles[i].Id);
            Assert.Equal(legacyProfiles[i].Name, profiles[i].Name);
            Assert.Equal(legacyProfiles[i].Host, profiles[i].Host);
            Assert.Equal(legacyProfiles[i].TcpPort, profiles[i].TcpPort);
            Assert.Equal(legacyProfiles[i].UdpPort, profiles[i].UdpPort);
            Assert.Equal(legacyProfiles[i].PskHex, profiles[i].PskHex);
            Assert.Equal(legacyProfiles[i].NodeKeyHex, profiles[i].NodeKeyHex);
            Assert.Equal(legacyProfiles[i].ClientId, profiles[i].ClientId);
            Assert.Equal(legacyProfiles[i].Network, profiles[i].Network);
            Assert.Equal(legacyProfiles[i].DeviceName, profiles[i].DeviceName);
        }
        Assert.Equal("work", profiles.Single(p => p.Id == activeId).Name);

        // routing.json slots: fullTunnel / transport / dnsMode+dohProvider / localSubnets (+ bad CIDR kept per-entry) + preferred exit node.
        using var routing = new RoutingSettings(Path.Combine(_dir, "routing.json"));
        Assert.True(routing.FullTunnel);
        Assert.Equal(IdNet.Core.Mesh.DataTransport.Tcp, routing.Transport);
        Assert.Equal("direct-doh", routing.DnsMode.ToWire());
        Assert.Equal("google", routing.DohProvider);
        Assert.Equal(["192.168.7.0/24", "not-a-cidr"], routing.LocalSubnets); // the kernel rejects the bad one at connect time — migration keeps it verbatim
        Assert.Equal("deadbeef", routing.DefaultExitNodeId);

        // AllowedApps has no shared slot yet (task 09): its raw JSON rode along into the migration-owned carry-over file.
        var carried = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(LegacySettingsMigration.AllowedAppsCarryOverPath(_dir)));
        Assert.Equal(["com.foo.app", "com.bar.app"], carried);

        // access-rules.json + port-forwards.json: ids verbatim, readable by the Core stores' own (case-sensitive) loader.
        using var store = new AccessRuleStore(Path.Combine(_dir, "access-rules.json"));
        Assert.Equal(rules, store.Rules, RuleByIdComparer.Instance);
        using var fwd = new PortForwardStore(Path.Combine(_dir, "port-forwards.json"));
        Assert.Equal(forwards, fwd.Forwards, ForwardByIdComparer.Instance);
    }

    // ---- idempotence ------------------------------------------------------------------------------------------

    [Fact]
    public void Second_Run_Noops_And_Never_Clobbers_Newer_Data()
    {
        var prefs = FullLegacyPrefs([new LegacyProfile { Name = "home", Host = "h", PskHex = "aa" }], activeIndex: 0,
            [new PeerAccessRule("rule-1", "abcd", PeerAccessAction.Allow)], []);
        var first = Run(prefs, out _, clearPrefsOnSuccess: true);
        Assert.True(first.ClearedLegacyPrefs);

        // The user edits the fresh stores through the normal paths…
        var profilesPath = Path.Combine(_dir, "profiles.json");
        var (profiles, activeId) = ProfileStore.Load(profilesPath);
        ProfileStore.Save(profiles.Select(p => p with { Name = "renamed-newer" }).ToList(), activeId, profilesPath);
        var routingBytes = File.ReadAllBytes(Path.Combine(_dir, "routing.json"));
        var rulesBytes = File.ReadAllBytes(Path.Combine(_dir, "access-rules.json"));

        // …then startup runs the migration again (prefs already cleared): a total no-op.
        var second = Run(prefs, out _, clearPrefsOnSuccess: true);
        Assert.Empty(second.Migrated);
        Assert.Empty(second.SeededDefaults); // existing stores are never re-seeded over
        Assert.False(second.ClearedLegacyPrefs); // nothing legacy was seen → the prefs were not touched again
        Assert.True(second.Succeeded);

        Assert.Equal("renamed-newer", ProfileStore.Load(profilesPath).Profiles.Single().Name);
        Assert.Equal(routingBytes, File.ReadAllBytes(Path.Combine(_dir, "routing.json")));
        Assert.Equal(rulesBytes, File.ReadAllBytes(Path.Combine(_dir, "access-rules.json")));
    }

    [Fact]
    public void Re_Run_With_Prefs_Still_Present_Is_Harmless()
    {
        // The retry path (writes OK but the pref-clear callback absent/failed): running again lands the same values.
        var prefs = FullLegacyPrefs([new LegacyProfile { Name = "home", Host = "h", PskHex = "aa" }], activeIndex: 0, [], []);
        var first = Run(prefs, out _, clearPrefsOnSuccess: false);
        var second = Run(prefs, out _, clearPrefsOnSuccess: false);
        Assert.Equal(first.Migrated, second.Migrated);
        Assert.False(second.ClearedLegacyPrefs);
        using var routing = new RoutingSettings(Path.Combine(_dir, "routing.json"));
        Assert.Equal(["192.168.7.0/24", "not-a-cidr"], routing.LocalSubnets); // not doubled, not drifted
    }

    // ---- corrupt sections -------------------------------------------------------------------------------------

    [Fact]
    public void Corrupt_Sections_Are_Skipped_Loudly_And_Never_Throw()
    {
        const string badProfiles = "{ this is not json";
        const string badRules = "[\"oops\",";
        var prefs = new DictionaryReader(new()
        {
            [LegacySettingsMigration.ProfilesKey] = badProfiles,
            [LegacySettingsMigration.ConnectionSettingsKey] = SerializeDefault(new LegacyConnectionSettings(true, ["com.x"]) { LocalSubnets = ["10.1.0.0/16"] }),
            [LegacySettingsMigration.AccessRulesKey] = badRules,
            [LegacySettingsMigration.PortForwardsKey] = JsonSerializer.Serialize(new List<PortForwardRule> { new("fwd-1", 9001, "192.168.1.50", 22) }, Camel),
        });

        var result = Run(prefs, out var logs, clearPrefsOnSuccess: true); // must NOT throw despite two garbage blobs

        Assert.Equal(["profiles", "access-rules"], result.SkippedCorruptSections);
        Assert.Equal(["routing", "port-forwards"], result.Migrated);
        Assert.True(result.Succeeded);
        Assert.Contains(logs, l => l.Contains("CORRUPT profiles_json"));
        Assert.Contains(logs, l => l.Contains("CORRUPT access_rules_json"));

        // Nothing is lost: the raw bytes are stashed in the migration-owned dir…
        Assert.Equal(badProfiles, File.ReadAllText(Path.Combine(_dir, LegacySettingsMigration.MigrationDirName, $"{LegacySettingsMigration.ProfilesKey}.corrupt.json")));
        Assert.Equal(badRules, File.ReadAllText(Path.Combine(_dir, LegacySettingsMigration.MigrationDirName, $"{LegacySettingsMigration.AccessRulesKey}.corrupt.json")));
        // …the good sections still landed…
        using (var routing = new RoutingSettings(Path.Combine(_dir, "routing.json")))
        {
            Assert.Equal(["10.1.0.0/16"], routing.LocalSubnets);
        }

        using var fwd = new PortForwardStore(Path.Combine(_dir, "port-forwards.json"));
        Assert.Single(fwd.Forwards);
        // …and startup gets default stores where a corrupt section left none.
        var (profiles, activeId) = ProfileStore.Load(Path.Combine(_dir, "profiles.json"));
        Assert.Single(profiles);
        Assert.Equal(profiles[0].Id, activeId);
    }

    [Fact]
    public void Unparseable_Dns_And_Transport_Values_Fall_Back_Not_Fail()
    {
        // The old EffectiveX accessors' tolerance must survive: unknown mode → system, garbage provider → default preset.
        var prefs = new DictionaryReader(new()
        {
            [LegacySettingsMigration.ConnectionSettingsKey] = SerializeDefault(new LegacyConnectionSettings(false, []) { Transport = "carrier-pigeon", DnsMode = "gateway", DohProvider = "not-a-provider" }),
        });

        var result = Run(prefs, out var logs, clearPrefsOnSuccess: true);

        Assert.True(result.Succeeded);
        Assert.Contains("routing", result.Migrated);
        using var routing = new RoutingSettings(Path.Combine(_dir, "routing.json"));
        Assert.False(routing.FullTunnel);
        Assert.Equal(IdNet.Core.Mesh.DataTransport.Udp, routing.Transport);
        Assert.Equal("system", routing.DnsMode.ToWire());
        Assert.Equal(IdNet.Core.Dns.DohProviders.DefaultPreset, routing.DohProvider);
    }

    // ---- fresh install ----------------------------------------------------------------------------------------

    [Fact]
    public void Empty_Prefs_Fresh_Install_Produces_Default_Stores()
    {
        var prefs = new DictionaryReader([]);

        var result = Run(prefs, out _, clearPrefsOnSuccess: true);

        Assert.Empty(result.Migrated);
        Assert.Equal(["profiles", "routing", "access-rules", "port-forwards"], result.SeededDefaults);
        Assert.False(result.ClearedLegacyPrefs); // nothing legacy existed → the (empty) prefs file is not even touched
        Assert.False(prefs.WasCleared);

        var (profiles, activeId) = ProfileStore.Load(Path.Combine(_dir, "profiles.json"));
        Assert.Single(profiles); // one empty profile — the Droid behaviour so the UI always has something to select
        Assert.Equal(profiles[0].Id, activeId);
        using (var routing = new RoutingSettings(Path.Combine(_dir, "routing.json")))
        {
            Assert.Equal([RoutingSettings.DefaultLan], routing.LocalSubnets);
            Assert.True(routing.FullTunnel);
            Assert.Equal(IdNet.Core.Mesh.DataTransport.Udp, routing.Transport);
        }
        using (var rules = new AccessRuleStore(Path.Combine(_dir, "access-rules.json")))
        {
            Assert.Empty(rules.Rules);
        }

        using var fwd = new PortForwardStore(Path.Combine(_dir, "port-forwards.json"));
        Assert.Empty(fwd.Forwards);
    }

    // ---- legacy shapes ----------------------------------------------------------------------------------------

    [Fact]
    public void PreProfiles_Flat_Keys_Import_As_One_Profile_And_FullTunnel()
    {
        // A pre-profiles build stored host/psk_hex/tcp/full_tunnel as flat keys (the old ProfileStore.Load fallback).
        var prefs = new DictionaryReader(new()
        {
            [LegacySettingsMigration.HostKey] = "flat.example",
            [LegacySettingsMigration.PskHexKey] = "ff00",
            [LegacySettingsMigration.TcpKey] = "8443", // an int pref stringified by the reader seam
            [LegacySettingsMigration.FullTunnelKey] = "true",
        });

        var result = Run(prefs, out _, clearPrefsOnSuccess: true);

        Assert.Contains("profiles", result.Migrated);
        Assert.Contains("routing", result.Migrated);
        var (profiles, activeId) = ProfileStore.Load(Path.Combine(_dir, "profiles.json"));
        var p = Assert.Single(profiles);
        Assert.Equal("flat.example", p.Name);
        Assert.Equal("flat.example", p.Host);
        Assert.Equal(8443, p.TcpPort);
        Assert.Equal(7443, p.UdpPort); // key absent → the old default
        Assert.Equal("ff00", p.PskHex);
        Assert.Equal(p.Id, activeId);
        using var routing = new RoutingSettings(Path.Combine(_dir, "routing.json"));
        Assert.True(routing.FullTunnel);
    }

    [Fact]
    public void Active_Index_Out_Of_Range_Clamps()
    {
        var prefs = FullLegacyPrefs([new LegacyProfile { Name = "a" }, new LegacyProfile { Name = "b" }], activeIndex: 9, [], []);

        Run(prefs, out _, clearPrefsOnSuccess: true);

        var (profiles, activeId) = ProfileStore.Load(Path.Combine(_dir, "profiles.json"));
        Assert.Equal("b", profiles.Single(p => p.Id == activeId).Name); // clamped to the last entry, like Math.Clamp in the old Load
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>A full legacy prefs set exactly as the old Android stores wrote it: PascalCase for the profile/connection
    /// blobs (default serializer), camelCase for rules/forwards (their explicit naming policy).</summary>
    private static DictionaryReader FullLegacyPrefs(List<LegacyProfile> profiles, int activeIndex, List<PeerAccessRule> rules, List<PortForwardRule> forwards)
    {
        return new DictionaryReader(new()
        {
            [LegacySettingsMigration.ProfilesKey] = SerializeDefault(profiles),
            [LegacySettingsMigration.ActiveKey] = activeIndex.ToString(),
            [LegacySettingsMigration.ConnectionSettingsKey] = SerializeDefault(new LegacyConnectionSettings(true, ["com.foo.app", "com.bar.app"], "deadbeef", "tcp", "direct-doh", "google") { LocalSubnets = ["192.168.7.0/24", "not-a-cidr"] }),
            [LegacySettingsMigration.AccessRulesKey] = JsonSerializer.Serialize(rules, Camel),
            [LegacySettingsMigration.PortForwardsKey] = JsonSerializer.Serialize(forwards, Camel),
        });
    }

    private LegacyMigrationResult Run(DictionaryReader prefs, out List<string> logs, bool clearPrefsOnSuccess)
    {
        var sink = logs = [];
        return LegacySettingsMigration.Run(prefs, _dir, clearPrefsOnSuccess ? prefs.Clear : null, m => sink.Add(m));
    }

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The old stores' default options (PascalCase wire shape).</summary>
    private static string SerializeDefault(object value) => JsonSerializer.Serialize(value);

    /// <summary>Mirrors the Android ConnectionSettings record's JSON exactly (positional params + the LocalSubnets init property).</summary>
    private sealed record LegacyConnectionSettings(bool FullTunnel, List<string> AllowedApps, string? PreferredExitNodeId = null,
        string Transport = "udp", string DnsMode = "system", string? DohProvider = null)
    {
        public List<string> LocalSubnets { get; init; } = new();
    }

    /// <summary>Mirrors the Android Profile record's persisted fields (no id — Core mints those).</summary>
    private sealed class LegacyProfile
    {
        public string Name { get; init; } = "default";
        public string Host { get; init; } = "";
        public int TcpPort { get; init; } = 7443;
        public int UdpPort { get; init; } = 7443;
        public string PskHex { get; init; } = "";
        public string NodeKeyHex { get; init; } = "";
        public string ClientId { get; init; } = "";
        public string Network { get; init; } = "";
        public string DeviceName { get; init; } = "";
    }

    /// <summary>The dictionary seam: values as invariant strings, Clear() models removing the prefs file.</summary>
    private sealed class DictionaryReader(Dictionary<string, string?> values) : ILegacyKeyValueReader
    {
        public Dictionary<string, string?> Values { get; } = values;
        public bool WasCleared { get; private set; }

        public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;

        public void Clear()
        {
            Values.Clear();
            WasCleared = true;
        }
    }

    private sealed class RuleByIdComparer : IEqualityComparer<PeerAccessRule>
    {
        public static readonly RuleByIdComparer Instance = new();

        public bool Equals(PeerAccessRule? x, PeerAccessRule? y) =>
            x is not null && y is not null && x.Id == y.Id && x.NodeId == y.NodeId && x.Action == y.Action &&
            (x.Ports ?? []).SequenceEqual(y.Ports ?? []);

        public int GetHashCode(PeerAccessRule r) => HashCode.Combine(r.Id, r.NodeId, r.Action);
    }

    private sealed class ForwardByIdComparer : IEqualityComparer<PortForwardRule>
    {
        public static readonly ForwardByIdComparer Instance = new();

        public bool Equals(PortForwardRule? x, PortForwardRule? y) =>
            x is not null && y is not null && x.Id == y.Id && x.ListenPort == y.ListenPort && x.TargetIp == y.TargetIp && x.TargetPort == y.TargetPort;

        public int GetHashCode(PortForwardRule r) => HashCode.Combine(r.Id, r.ListenPort, r.TargetIp, r.TargetPort);
    }
}
