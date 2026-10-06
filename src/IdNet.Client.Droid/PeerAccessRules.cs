using System.Text.Json;
using Android.Content;
using IdNet.Core.Mesh;

namespace IdNet.Client.Droid;

/// <summary>The phone's per-peer access rules (plan mesh-inter-device-access): one JSON array in the "idnet"
/// SharedPreferences file, exposed to every MeshNode of this process through a single shared PeerAccessPolicy. A rule
/// change takes effect on the very next packet — no tunnel restart.</summary>
public static class PeerAccessRules
{
    private const string Key = "access_rules_json";

    /// <summary>The one policy instance all mesh nodes consult; swapped in place when rules change.</summary>
    public static readonly PeerAccessPolicy Policy = new();

    public static List<PeerAccessRule> Load(Context ctx)
    {
        var sp = ctx.GetSharedPreferences(ProfileStore.PrefsFile, FileCreationMode.Private)!;
        if (sp.GetString(Key, null) is string json)
            try { return JsonSerializer.Deserialize<List<PeerAccessRule>>(json, JsonOpts) ?? []; } catch (JsonException) { }
        return [];
    }

    public static void Save(Context ctx, List<PeerAccessRule> rules)
    {
        var editor = ctx.GetSharedPreferences(ProfileStore.PrefsFile, FileCreationMode.Private)?.Edit();
        if (editor is not null)
        {
            editor.PutString(Key, JsonSerializer.Serialize(rules, JsonOpts));
            editor.Apply();
        }
        Policy.SetRules(rules); // live: the running tunnel enforces this from the next packet on
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}
