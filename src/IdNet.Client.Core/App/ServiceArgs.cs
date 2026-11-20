using System.Text.Json;

namespace IdNet.Client.App;

/// <summary>plan windows-client-real-service: the Windows service's argument source. The installer writes the client's
/// start-up arguments (exactly what <c>CliOptions.Parse</c> already consumes: <c>--config</c>, <c>--web</c>,
/// <c>--web-host</c>, …) into an ACL-restricted <c>service-args.json</c> beside the exe, so binPath carries only
/// <c>&lt;exe&gt; --service</c> — SCM ImagePath quoting never touches a join URL's <c>&amp;</c>/<c>%</c> and no
/// secrets are visible in <c>sc qc</c>. Pure file parsing, testable off-Windows.</summary>
public static class ServiceArgs
{
    /// <summary>Writes the service arguments as the same JSON array of strings <see cref="Load"/> reads (the installer
    /// side of the contract, spec #215): compact JSON whose ACL is restricted to SYSTEM + Administrators on every
    /// save (#277 — the file can carry a one-time join URL, so it is never left at the directory's inherited ACL).</summary>
    public static void Save(string path, IReadOnlyList<string> args)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(args.ToArray()));
        WindowsSecretAcl.Apply(path);
    }

    /// <summary>Reads a JSON file holding an array of strings and returns the args verbatim — no shell-style
    /// unescaping happens here (the file is not a command line). Throws with a clear, path-naming message when the
    /// file is missing, is not valid JSON, is not an array, or carries non-string entries.</summary>
    public static string[] Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"the service args file is missing: {path}", path);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException($"the service args file must be a JSON array of strings: {path} (got {root.ValueKind})");
            }

            var args = new string[root.GetArrayLength()];
            var i = 0;
            foreach (var entry in root.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"the service args file entry {i} is not a string: {path}");
                }

                args[i++] = entry.GetString()!;
            }

            return args;
        }
        catch (JsonException ex)
        {
            throw new FormatException($"the service args file is not valid JSON: {path} ({ex.Message})", ex);
        }
    }
}
