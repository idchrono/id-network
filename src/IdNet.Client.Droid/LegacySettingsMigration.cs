using System.Globalization;
using System.Text.Json;
// Aliased historically: the (now-deleted) legacy ProfileStore.cs used to declare its OWN Profile/ProfileStore in this
// namespace, which shadowed Core's. The aliases remain so this file reads the same as when both files existed. RoutingSettings/stores below have no clash.
using CoreProfile = IdNet.Client.Storage.Profile;
using CoreProfileStore = IdNet.Client.Storage.ProfileStore;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Client.Droid;

/// <summary>The legacy SharedPreferences read surface (plan android-web-ui-parity task 06): every stored value as an
/// invariant-culture <see cref="string"/> regardless of its native type (int → "7443", bool → "true"/"false"), null =
/// never set. Implemented over a real SharedPreferences file on-device (AppHost.cs) and over a dictionary in tests —
/// the seam that keeps <see cref="LegacySettingsMigration"/> free of Android types and host-testable.</summary>
public interface ILegacyKeyValueReader
{
    /// <summary>The raw value under <paramref name="key"/>, or null when the key was never written.</summary>
    string? Get(string key);
}

/// <summary>What one migration run did (plan android-web-ui-parity task 06).</summary>
/// <param name="Migrated">Sections whose legacy data landed in the shared stores ("profiles", "routing",
/// "access-rules", "port-forwards").</param>
/// <param name="SeededDefaults">Stores created with fresh-install defaults because neither legacy data nor an
/// existing store file existed for them.</param>
/// <param name="SkippedCorruptSections">Sections whose legacy blob failed to parse — skipped loudly, original bytes
/// stashed losslessly under the migration dir so nothing is lost even after the prefs are cleared.</param>
/// <param name="Succeeded">False only when a store WRITE failed (disk problem): the prefs were kept intact, so the
/// next start retries.</param>
/// <param name="ClearedLegacyPrefs">True when the old prefs were removed — happens ONLY on a successful run that
/// actually found legacy data.</param>
public sealed record LegacyMigrationResult(
    IReadOnlyList<string> Migrated,
    IReadOnlyList<string> SeededDefaults,
    IReadOnlyList<string> SkippedCorruptSections,
    bool Succeeded,
    bool ClearedLegacyPrefs);

/// <summary>One-time move of the phone's pre-shared-store configuration (the "idnet" SharedPreferences file written by
/// the old Android-only ProfileStore / PeerAccessRules / PortForwardRules) onto the shared Client.Core JSON stores in
/// <see cref="ConfigPaths.Directory"/>. Runs BEFORE the app-wide DesktopApp is constructed, so the new stores win from
/// the first boot after the upgrade.
///
/// Semantics (plan android-web-ui-parity task 06):
/// <list type="bullet">
/// <item><b>profiles</b>: the legacy array + active INDEX become profiles.json with fresh Core ids; the profile at the
/// clamped index becomes the active id. A pre-profiles flat shape (host/psk_hex/tcp/udp) imports as one profile,
/// exactly like the old ProfileStore.Load did.</item>
/// <item><b>routing</b>: connection_settings_json lands its slots through RoutingSettings' own setters — fullTunnel,
/// transport, dnsMode+dohProvider (normalized: an old "gateway"/unknown mode reads as system, an unresolvable
/// provider keeps the default), localSubnets (a bad CIDR is KEPT per-entry — the kernel rejects it at connect time,
/// same contract as SetLocalSubnets itself) and PreferredExitNodeId → the routing default exit node. AllowedApps has
/// NO shared-store slot yet (RoutingSettings is HIGH blast radius — the slot rides with task 09), so its raw JSON is
/// preserved losslessly at legacy-migration/allowed-apps.json for task 09 to pick up.</item>
/// <item><b>access-rules / port-forwards</b>: the camelCase legacy arrays are re-serialized in the Core stores' exact
/// file shape (PascalCase — a byte-copy would deserialize property-less because S.T.J matches case-sensitively by
/// default); rule ids survive verbatim.</item>
/// <item>A corrupt blob never throws and never blocks startup: that section is skipped loudly and its raw bytes stashed
/// under &lt;configDir&gt;/legacy-migration/&lt;key&gt;.corrupt.json.</item>
/// <item>The old prefs are cleared ONLY after every reachable section wrote successfully (and only when legacy data was
/// actually found). A store file that already exists is NEVER overwritten here — seeding defaults for absent stores on
/// top of an existing one must not clobber newer data, which together with the pref clear makes re-runs no-ops.</item>
/// </list></summary>
public static class LegacySettingsMigration
{
    /// <summary>The legacy SharedPreferences file name (the old ProfileStore.PrefsFile).</summary>
    public const string PrefsFileName = "idnet";

    // The exact key names the old Android-only stores used (ProfileStore.cs / PeerAccessRules.cs / PortForwardRules.cs).
    internal const string ProfilesKey = "profiles_json";
    internal const string ActiveKey = "active_profile";
    internal const string ConnectionSettingsKey = "connection_settings_json";
    internal const string AccessRulesKey = "access_rules_json";
    internal const string PortForwardsKey = "port_forwards_json";
    internal const string HostKey = "host";
    internal const string PskHexKey = "psk_hex";
    internal const string TcpKey = "tcp";
    internal const string UdpKey = "udp";
    internal const string FullTunnelKey = "full_tunnel";

    /// <summary>Subdirectory of the config dir this migration owns: stashed corrupt blobs + the AllowedApps carry-over.
    /// Nothing else reads it; task 09 consumes allowed-apps.json and may retire the rest.</summary>
    public const string MigrationDirName = "legacy-migration";

    /// <summary>The AllowedApps carry-over file (task 09 picks it up when RoutingSettings grows the slot): the raw JSON
    /// text of the legacy AllowedApps array, byte-for-byte.</summary>
    public static string AllowedAppsCarryOverPath(string configDir) => Path.Combine(configDir, MigrationDirName, "allowed-apps.json");

    /// <summary>Migrate, then optionally clear the old prefs. Never throws for data problems — a bad blob is skipped
    /// and reported in the result; only an unwritable config dir can make the run incomplete (prefs stay intact).</summary>
    /// <param name="prefs">Read seam over the old key-value store (SharedPreferences on-device, dictionary in tests).</param>
    /// <param name="configDir">The shared state directory to write into (AppHost passes ConfigPaths.Directory after the
    /// OverrideDirectory assignment).</param>
    /// <param name="clearLegacyPrefs">Invoked once, ONLY when every section reached a terminal state with successful
    /// writes AND at least one legacy key was found.</param>
    /// <param name="log">Loud logging sink (AppLog on-device); null swallows.</param>
    public static LegacyMigrationResult Run(
        ILegacyKeyValueReader prefs,
        string configDir,
        Action? clearLegacyPrefs = null,
        Action<string>? log = null)
    {
        var migrated = new List<string>();
        var seeded = new List<string>();
        var corrupt = new List<string>();
        var succeeded = true;
        var sawAnyLegacyData = false;

        var profilesPath = Path.Combine(configDir, "profiles.json");
        var routingPath = Path.Combine(configDir, "routing.json");
        var accessRulesPath = Path.Combine(configDir, "access-rules.json");
        var portForwardsPath = Path.Combine(configDir, "port-forwards.json");
        var migrationDir = Path.Combine(configDir, MigrationDirName);

        void Log(string message) => log?.Invoke(message);
        // A blob that parsed-but-failed or threw: stash the raw bytes losslessly so "skip" never means "lose".
        void StashCorrupt(string key, string raw)
        {
            try
            {
                Directory.CreateDirectory(migrationDir);
                File.WriteAllText(Path.Combine(migrationDir, key + ".corrupt.json"), raw);
            }
            catch (Exception e) { succeeded = false; Log($"legacy-migration: CANNOT even stash the corrupt '{key}' blob ({e.Message}) — prefs will not be cleared"); }
        }

        // ---- 1. profiles (+ active selection, and the pre-profiles flat shape the old Load imported once) ----------
        List<CoreProfile>? profiles = null;
        string? activeId = null;
        if (prefs.Get(ProfilesKey) is string rawProfiles)
        {
            sawAnyLegacyData = true;
            try
            {
                // The legacy array is the Android Profile record's default-PascalCase JSON; every field it carries
                // exists on the Core Profile, which mints a fresh Id per instance (the legacy shape has no id).
                var list = JsonSerializer.Deserialize<List<CoreProfile>>(rawProfiles);
                if (list is { Count: > 0 })
                {
                    var index = Math.Clamp(ParseInt(prefs.Get(ActiveKey)) ?? 0, 0, list.Count - 1);
                    (profiles, activeId) = (list, list[index].Id);
                }
            }
            catch (JsonException e)
            {
                corrupt.Add("profiles");
                Log($"legacy-migration: CORRUPT profiles_json skipped ({e.Message}); raw bytes kept at {migrationDir}");
                StashCorrupt(ProfilesKey, rawProfiles);
            }
        }
        else
        {
            var flatHost = prefs.Get(HostKey);
            var flatPsk = prefs.Get(PskHexKey);
            if (!string.IsNullOrEmpty(flatHost) || !string.IsNullOrEmpty(flatPsk))
            {
                sawAnyLegacyData = true; // pre-profiles build: one implicit profile under the host name, like the old Load did
                profiles =
                [
                    new CoreProfile
                    {
                        Name = string.IsNullOrEmpty(flatHost) ? "default" : flatHost!,
                        Host = flatHost ?? "",
                        TcpPort = ParseInt(prefs.Get(TcpKey)) ?? 7443,
                        UdpPort = ParseInt(prefs.Get(UdpKey)) ?? 7443,
                        PskHex = flatPsk ?? "",
                    },
                ];
                activeId = profiles[0].Id;
            }
            // Neither shape present → nothing legacy here; defaults get seeded at the end.
        }

        if (profiles is not null)
        {
            try { CoreProfileStore.Save(profiles, activeId, profilesPath); migrated.Add("profiles"); }
            catch (Exception e) { succeeded = false; Log($"legacy-migration: profiles.json write FAILED ({e.Message}) — prefs kept for a retry"); }
        }

        // ---- 2. connection settings → routing.json slots ----------------------------------------------------------
        var rawConnectionSettings = prefs.Get(ConnectionSettingsKey);
        bool? flatFullTunnel = prefs.Get(FullTunnelKey) is string ft && bool.TryParse(ft, out var fb) ? fb : null;
        sawAnyLegacyData |= rawConnectionSettings is not null || flatFullTunnel is not null;
        if (rawConnectionSettings is not null || flatFullTunnel is not null)
        {
            JsonDocument? doc = null;
            if (rawConnectionSettings is not null)
            {
                try { doc = JsonDocument.Parse(rawConnectionSettings); }
                catch (JsonException e)
                {
                    corrupt.Add("routing");
                    Log($"legacy-migration: CORRUPT connection_settings_json skipped ({e.Message}); raw bytes kept at {migrationDir}");
                    StashCorrupt(ConnectionSettingsKey, rawConnectionSettings);
                }
            }

            try
            {
                var root = doc?.RootElement;
                var fullTunnel = ReadBool(root, "FullTunnel") ?? flatFullTunnel ?? false;
                var localSubnets = ReadStringList(root, "LocalSubnets"); // missing key on a fresh-enough phone = explicit empty (the old record's default), NOT the desktop DefaultLan
                var transport = ReadString(root, "Transport");
                var dnsMode = ReadString(root, "DnsMode");
                var dohProvider = ReadString(root, "DohProvider");
                var preferredExitNode = ReadString(root, "PreferredExitNodeId");

                using var routing = new RoutingSettings(routingPath);
                routing.SetLocalSubnets(localSubnets ?? []);
                routing.SetFullTunnel(fullTunnel);
                if (transport is not null && routing.SetTransport(transport) is string terr)
                {
                    Log($"legacy-migration: transport slot skipped — {terr}");
                }
                // Normalize like both platforms' read paths already do: only "direct-doh" survives, everything else is system; an unresolvable provider keeps whatever the store defaults to.
                var modeWire = string.Equals(dnsMode?.Trim(), ClientDnsModes.DirectDoh, StringComparison.OrdinalIgnoreCase) ? ClientDnsModes.DirectDoh : ClientDnsModes.System;
                var provider = dohProvider?.Trim();
                if (!string.IsNullOrEmpty(provider) && DohProviders.Resolve(provider) is null)
                {
                    Log($"legacy-migration: DoH provider '{provider}' does not resolve — left at the default preset");
                    provider = null;
                }
                if (routing.SetDns(modeWire, provider) is string derr)
                {
                    Log($"legacy-migration: DNS slots rejected ({derr}) — defaults stand");
                }

                if (!string.IsNullOrWhiteSpace(preferredExitNode) && routing.SetDefaultExitNode(preferredExitNode) is string xerr)
                {
                    Log($"legacy-migration: preferred exit node skipped — {xerr}");
                }

                // AllowedApps has no RoutingSettings slot yet (task 09): carry the RAW JSON text over losslessly.
                if (root is { } r && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("AllowedApps", out var apps))
                {
                    Directory.CreateDirectory(migrationDir);
                    File.WriteAllText(AllowedAppsCarryOverPath(configDir), apps.GetRawText());
                }

                migrated.Add("routing");
            }
            catch (Exception e)
            {
                succeeded = false;
                Log($"legacy-migration: routing.json write FAILED ({e.Message}) — prefs kept for a retry");
            }
            finally { doc?.Dispose(); }
        }

        // ---- 3./4. access rules + port forwards: parse camelCase, re-serialize in the Core stores' exact shape -----
        if (prefs.Get(AccessRulesKey) is string rawRules)
        {
            sawAnyLegacyData = true;
            try
            {
                var rules = JsonSerializer.Deserialize<List<PeerAccessRule>>(rawRules, LegacyCamelCase) ?? [];
                WriteJsonAtomic(accessRulesPath, JsonSerializer.Serialize(rules)); // ids verbatim; PascalCase like every Core writer
                migrated.Add("access-rules");
            }
            catch (JsonException e)
            {
                corrupt.Add("access-rules");
                Log($"legacy-migration: CORRUPT access_rules_json skipped ({e.Message}); raw bytes kept at {migrationDir}");
                StashCorrupt(AccessRulesKey, rawRules);
            }
            catch (Exception e) { succeeded = false; Log($"legacy-migration: access-rules.json write FAILED ({e.Message}) — prefs kept for a retry"); }
        }

        if (prefs.Get(PortForwardsKey) is string rawForwards)
        {
            sawAnyLegacyData = true;
            try
            {
                // Entries are kept as-is: the Core PortForwardStore drops invalid ones on load — the same contract the old Android Sanitize applied.
                var forwards = JsonSerializer.Deserialize<List<PortForwardRule>>(rawForwards, LegacyCamelCase) ?? [];
                WriteJsonAtomic(portForwardsPath, JsonSerializer.Serialize(forwards));
                migrated.Add("port-forwards");
            }
            catch (JsonException e)
            {
                corrupt.Add("port-forwards");
                Log($"legacy-migration: CORRUPT port_forwards_json skipped ({e.Message}); raw bytes kept at {migrationDir}");
                StashCorrupt(PortForwardsKey, rawForwards);
            }
            catch (Exception e) { succeeded = false; Log($"legacy-migration: port-forwards.json write FAILED ({e.Message}) — prefs kept for a retry"); }
        }

        // ---- 5. every store must exist when we leave: seed defaults only where the file is absent (never clobber) ---
        SeedIfMissing(profilesPath, () =>
        {
            var (list, active) = CoreProfileStore.Load(profilesPath); // missing/corrupt → one empty profile, exactly the Droid behaviour
            CoreProfileStore.Save(list, active, profilesPath);
        }, seeded, Log);
        SeedIfMissing(routingPath, () => RoutingSettings.Save(routingPath, [RoutingSettings.DefaultLan]), seeded, Log);
        SeedIfMissing(accessRulesPath, () => WriteJsonAtomic(accessRulesPath, "[]"), seeded, Log);
        SeedIfMissing(portForwardsPath, () => WriteJsonAtomic(portForwardsPath, "[]"), seeded, Log);

        // ---- 6. old prefs go away ONLY after all sections reached terminal states with successful writes -----------
        var cleared = false;
        if (succeeded && sawAnyLegacyData && clearLegacyPrefs is not null)
        {
            try { clearLegacyPrefs(); cleared = true; Log("legacy-migration: legacy SharedPreferences cleared"); }
            catch (Exception e) { Log($"legacy-migration: clearing the legacy prefs failed ({e.Message}) — harmless, a re-run no-ops on existing stores"); }
        }

        return new LegacyMigrationResult(migrated, seeded, corrupt, succeeded, cleared);
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>The legacy blobs were written with PropertyNamingPolicy.CamelCase (PeerAccessRules/PortForwardRules).</summary>
    private static readonly JsonSerializerOptions LegacyCamelCase = new() { PropertyNameCaseInsensitive = true };

    private static void SeedIfMissing(string path, Action writeDefault, List<string> seeded, Action<string> log)
    {
        if (File.Exists(path))
        {
            return; // an existing store wins — idempotent re-runs never clobber newer data
        }

        try { writeDefault(); seeded.Add(Path.GetFileNameWithoutExtension(path)); }
        catch (Exception e) { log($"legacy-migration: seeding {path} failed ({e.Message})"); }
    }

    /// <summary>tmp+move + 0600 by convention — the exact persistence contract of the Core stores this file feeds.</summary>
    private static void WriteJsonAtomic(string path, string json)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is not null)
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true); // rename is atomic on POSIX (and Android is Linux)
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
        }
    }

    private static int? ParseInt(string? raw) => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool? ReadBool(JsonElement? root, string name) =>
        root is { } r && r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : null;

    private static string? ReadString(JsonElement? root, string name) =>
        root is { } r && r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() : null;

    private static List<string>? ReadStringList(JsonElement? root, string name)
    {
        if (root is not { } r || r.ValueKind != JsonValueKind.Object || !r.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
            {
                list.Add(s); // bad CIDRs are KEPT — RoutingSettings.SetLocalSubnets keeps them and the kernel rejects at connect time
            }
        }

        return list;
    }
}
