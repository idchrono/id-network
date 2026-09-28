using System.Text.Json;

namespace IdNet.Client.Rules;

public enum DomainRuleType { Include, Exclude }

public sealed record DomainRule(string Id, string Pattern, DomainRuleType Type, bool Enabled);

public static class DomainRuleStore
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "domain-rules.json");

    public static List<DomainRule> Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<DomainRule>>(File.ReadAllText(path)) ?? []; }
        catch { return []; }
    }

    public static void Save(List<DomainRule> rules, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rules, new JsonSerializerOptions { WriteIndented = false }));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            try { File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { }
    }
}
