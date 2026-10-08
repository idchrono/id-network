using System.Web;

namespace IdNet.Client;

/// <summary>Parses the <c>idnet://</c> deep link the join page's "Open in idnet app" button fires
/// (<c>idnet://join?url=&lt;config url&gt;</c>) into the config URL it carries — the single source of truth,
/// kept out of Program.cs so it is unit-testable (plan join-links, deep-link phase).</summary>
public static class DeepLink
{
    public const string Scheme = "idnet";

    /// <summary>The config url a deep link carries, or null when the link is not in the expected form.</summary>
    public static string? ConfigUrl(string? deepLink)
    {
        if (string.IsNullOrWhiteSpace(deepLink))
        {
            return null;
        }

        if (!Uri.TryCreate(deepLink, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var url = HttpUtility.ParseQueryString(uri.Query)["url"];
        return string.IsNullOrWhiteSpace(url) ? null : url!;
    }
}
