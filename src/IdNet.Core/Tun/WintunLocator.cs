using System.IO;

namespace IdNet.Core.Tun;

/// <summary>Where a Windows client may find <c>wintun.dll</c> (spec #215 follow-up). Two layouts exist: a local
/// <c>scripts/build.ps1</c> output ships the DLL next to the exe, while the published one-file build embeds it and the
/// single-file host extracts native libraries into a temporary directory listed in the
/// <c>NATIVE_DLL_SEARCH_DIRECTORIES</c> AppContext data. The OS default search covers only the first — a bare
/// <c>NativeLibrary.TryLoad("wintun.dll")</c> cannot see the extraction directory, which made a freshly installed
/// published client fail with "wintun.dll not found" even though the DLL was inside the exe.</summary>
public static class WintunLocator
{
    /// <summary>The DLL name the P/Invoke declarations and the probe use.</summary>
    public const string FileName = "wintun.dll";

    /// <summary>The AppContext data key the single-file host publishes the extracted native search directories under.</summary>
    public const string NativeSearchDirectoriesKey = "NATIVE_DLL_SEARCH_DIRECTORIES";

    /// <summary>Candidate absolute paths in probe order: <paramref name="baseDirectory"/> first, then every extracted
    /// native search directory; de-duplicated case-insensitively (Windows paths). Nonexistent paths are returned too —
    /// the caller probes them with <c>NativeLibrary.TryLoad</c> or <c>File.Exists</c>.</summary>
    public static IReadOnlyList<string> Candidates(string baseDirectory, IEnumerable<string> nativeSearchDirectories)
    {
        var candidates = new List<string>();
        Add(Path.Combine(baseDirectory, FileName));
        foreach (var directory in nativeSearchDirectories)
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Add(Path.Combine(directory.Trim(), FileName));
            }
        }

        return candidates;

        void Add(string path)
        {
            if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(path);
            }
        }
    }

    /// <summary>The directories the single-file host extracted native libraries into (empty for a framework-dependent
    /// or non-single-file run).</summary>
    public static IReadOnlyList<string> DefaultNativeSearchDirectories() =>
        (AppContext.GetData(NativeSearchDirectoriesKey) as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
