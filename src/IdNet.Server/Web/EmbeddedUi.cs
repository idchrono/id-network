using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace IdNet.Server.Web;

/// <summary>The UI files embedded in the binary (<c>IdNet.Server.Web.static.*</c>), served from memory through a
/// catch-all route. A small stand-in for UseStaticFiles: the file set is flat and fixed, and Kestrel's kernel
/// sendfile wants a physical path — so the body is a plain copy. The whole UI is a few dozen KB.</summary>
internal sealed class EmbeddedUi
{
    private static readonly FileExtensionContentTypeProvider Types = new();

    private readonly Dictionary<string, byte[]> _files;
    private readonly Dictionary<string, byte[]> _installers; // spec #215: rendered templates, never served raw by Serve()

    private EmbeddedUi(Dictionary<string, byte[]> files, Dictionary<string, byte[]> installers)
    {
        _files = files;
        _installers = installers;
    }

    public static EmbeddedUi Load(Assembly assembly)
    {
        const string prefix = "IdNet.Server.Web.static.";
        const string installerPrefix = "IdNet.Server.Web.installers.";
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var installers = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                files[name[prefix.Length..]] = Read(assembly, name);
            }
            else if (name.StartsWith(installerPrefix, StringComparison.Ordinal))
            {
                installers[name[installerPrefix.Length..]] = Read(assembly, name);
            }
        }
        return new EmbeddedUi(files, installers);
    }

    private static byte[] Read(Assembly assembly, string name)
    {
        using var s = assembly.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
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

    /// <summary>Raw bytes of an embedded INSTALLER template (spec #215). Separate from <see cref="TryGet"/> so the
    /// catch-all static route can never serve a raw placeholder template.</summary>
    public byte[]? TryGetInstaller(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains(".."))
        {
            return null; // flat layout, no traversal
        }

        return _installers.TryGetValue(file, out var data) ? data : null;
    }

    /// <summary>Raw bytes of an embedded file (the join page template is substituted before serving).</summary>
    public byte[]? TryGet(string path)
    {
        var file = path.TrimStart('/');
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\') || file.Contains(".."))
        {
            return null; // flat layout, no traversal
        }

        return _files.TryGetValue(file, out var data) ? data : null;
    }
}
