using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace IdNet.Client.Web;

/// <summary>The UI files embedded in the binary (<c>IdNet.Client.Web.static.*</c>), served from memory through a
/// catch-all route — the same stand-in for UseStaticFiles the server uses (flat layout, no traversal, small set).</summary>
internal sealed class EmbeddedUi
{
    private static readonly FileExtensionContentTypeProvider Types = new();

    private readonly Dictionary<string, byte[]> _files;
    private readonly string _prefix;

    private EmbeddedUi(string prefix, Dictionary<string, byte[]> files) { _prefix = prefix; _files = files; }

    public static EmbeddedUi Load(Assembly assembly, string prefix)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var s = assembly.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files[name[prefix.Length..]] = ms.ToArray();
        }
        return new EmbeddedUi(prefix, files);
    }

    public IResult Serve(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains(".."))
        {
            return Results.NotFound(); // flat layout, no traversal
        }

        if (!_files.TryGetValue(file, out var data))
        {
            return Results.NotFound();
        }

        return Results.File(data, Types.TryGetContentType(file, out var ct) ? ct : "application/octet-stream");
    }
}
