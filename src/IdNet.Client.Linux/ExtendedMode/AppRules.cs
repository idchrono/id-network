using System.Text.Json;

namespace IdNet.Client.Linux.ExtendedMode;

public sealed record AppRule(string Id, string Name, string? ExePath, bool Enabled);

public static class AppRuleStore
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "app-rules.json");

    public static List<AppRule> Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<AppRule>>(File.ReadAllText(path)) ?? []; }
        catch { return []; }
    }

    public static void Save(List<AppRule> rules, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rules, new JsonSerializerOptions { WriteIndented = false }));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            try { File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { }
    }
}
