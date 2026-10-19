using System.Text.Json;
using Android.Content;
using IdNet.Core.Net;

namespace IdNet.Client.Droid;

/// <summary>The phone's port forwards (plan port-forwarding): one JSON array in the "idnet" SharedPreferences file,
/// exposed to the session relay through <see cref="Current"/> — a change takes effect on the next reconcile, no tunnel
/// restart. Validation delegates to IdNet.Core's <see cref="PortForward"/> so Android and the desktop store enforce
/// ONE identical truth (the CLI/API's exact error messages — "listen port must be in 1-65535" etc.).</summary>
public static class PortForwardRules
{
    private const string Key = "port_forwards_json";
    private static readonly object Gate = new();
    private static List<PortForwardRule> _rules = [];

    /// <summary>Raised after a mutating call actually changed the in-memory list — the VpnService reconciles the
    /// live relay on it, mirroring the desktop store's Changed event.</summary>
    public static event Action? Changed;

    /// <summary>The current forwards — a snapshot copy, safe to iterate from any thread (the relay reads it at every Apply).</summary>
    public static IReadOnlyList<PortForwardRule> Current { get { lock (Gate) { return _rules.ToList(); } } }

    /// <summary>Reads the persisted list from prefs, dropping invalid entries (a hand edit must never put an
    /// unvalidated rule in front of the relay) and seeding the live accessor.</summary>
    public static List<PortForwardRule> Load(Context ctx)
    {
        var sp = ctx.GetSharedPreferences(ProfileStore.PrefsFile, FileCreationMode.Private)!;
        var raw = new List<PortForwardRule>();
        if (sp.GetString(Key, null) is string json)
            try { raw = JsonSerializer.Deserialize<List<PortForwardRule>>(json, JsonOpts) ?? []; } catch (JsonException) { }

        lock (Gate)
        {
            _rules = Sanitize(raw);
            return _rules.ToList();
        }
    }

    /// <summary>Adds a forward: validates via the shared Core truth, canonicalizes the target IP, refuses a duplicate
    /// listen port (null) — mirroring the desktop store's Add contract.</summary>
    public static PortForwardRule? Add(Context ctx, int listenPort, string targetIp, int targetPort)
    {
        var listen = PortForward.ValidatePort(listenPort, "listen port");
        var ip = PortForward.ValidateTargetIp(targetIp);
        var target = PortForward.ValidatePort(targetPort, "target port");

        PortForwardRule? added = null;
        lock (Gate)
        {
            if (_rules.Any(r => r.ListenPort == listen))
            {
                return null; // duplicate listen port — the caller reports the conflict
            }

            added = new PortForwardRule(Guid.NewGuid().ToString("N"), listen, ip, target);
            _rules.Add(added);
            PersistLocked(ctx);
        }

        if (added is not null)
        {
            Changed?.Invoke(); // fire OUTSIDE the gate, like the desktop store
        }

        return added;
    }

    /// <summary>The PUT contract, like the desktop store: present args replace, nulls keep. False for an unknown id
    /// or when the merged listen port collides with another rule (nothing changed).</summary>
    public static bool Update(Context ctx, string id, int? listenPort, string? targetIp, int? targetPort)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var listen = listenPort is null ? null : (int?)PortForward.ValidatePort(listenPort.Value, "listen port");
        var ip = targetIp is null ? null : PortForward.ValidateTargetIp(targetIp);
        var target = targetPort is null ? null : (int?)PortForward.ValidatePort(targetPort.Value, "target port");

        bool updated;
        lock (Gate)
        {
            var i = _rules.FindIndex(r => r.Id == id);
            if (i < 0)
            {
                return false;
            }

            var merged = _rules[i] with
            {
                ListenPort = listen ?? _rules[i].ListenPort,
                TargetIp = ip ?? _rules[i].TargetIp,
                TargetPort = target ?? _rules[i].TargetPort,
            };
            if (_rules.Any(r => r.Id != id && r.ListenPort == merged.ListenPort))
            {
                return false; // merged rule discarded — the original stays, like the desktop store's Duplicate path
            }

            _rules[i] = merged;
            PersistLocked(ctx);
            updated = true;
        }

        if (updated)
        {
            Changed?.Invoke();
        }

        return updated;
    }

    /// <summary>Removes one rule by its id. True when it existed.</summary>
    public static bool Remove(Context ctx, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var removed = false;
        lock (Gate)
        {
            var before = _rules.Count;
            _rules.RemoveAll(r => r.Id == id.Trim());
            removed = _rules.Count < before;
            if (removed)
            {
                PersistLocked(ctx);
            }
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    /// <summary>Drops unvalidated entries and duplicate listen ports (first wins), canonicalizing each target — the
    /// same filtering contract as the desktop store's file loader.</summary>
    private static List<PortForwardRule> Sanitize(List<PortForwardRule> raw)
    {
        var valid = new List<PortForwardRule>(raw.Count);
        var seenPorts = new HashSet<int>();
        foreach (var rule in raw)
        {
            if (!PortForward.IsPortValid(rule.ListenPort) || !PortForward.IsPortValid(rule.TargetPort))
            {
                continue;
            }

            var ip = PortForward.TryCanonicalTargetIp(rule.TargetIp);
            if (ip is null || !seenPorts.Add(rule.ListenPort))
            {
                continue;
            }

            valid.Add(rule with { TargetIp = ip }); // canonicalized like every writer path
        }

        return valid;
    }

    private static void PersistLocked(Context ctx)
    {
        var editor = ctx.GetSharedPreferences(ProfileStore.PrefsFile, FileCreationMode.Private)?.Edit();
        if (editor is not null)
        {
            editor.PutString(Key, JsonSerializer.Serialize(_rules, JsonOpts));
            editor.Apply();
        }
        // editor null / apply failing: memory stays authoritative, like the desktop store on a disk problem
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}
