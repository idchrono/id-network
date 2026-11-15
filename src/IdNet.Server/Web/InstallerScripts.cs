using System.Text;
using IdNet.Core.Updates;

namespace IdNet.Server.Web;

/// <summary>The server-rendered install bootstraps (spec #215): the committed <c>install.sh</c>/<c>install.ps1</c>
/// templates with the page's validated downloads root and the current catalog offers baked in. The offer resolution
/// reuses <see cref="UpdateOffers.SelectOffer"/> with an empty current version, so the installer always gets exactly the
/// release an update check would offer that platform — the two surfaces cannot drift.</summary>
internal static class InstallerScripts
{
    /// <summary>The platforms the unix bootstrap knows (each gets an <c>OFFER_*</c> assignment; an unpublished one stays empty).</summary>
    public static readonly IReadOnlyList<string> UnixPlatforms = ["linux-x64", "linux-arm64", "osx-arm64"];

    /// <summary>Validates the <c>base</c> query value: an absolute https URL with a host and no userinfo/query/fragment,
    /// normalized to exactly one trailing slash. Anything else is refused (400) — the page supplies its own
    /// <c>location.origin</c> + <c>/downloads/</c>, and an install over cleartext is not offered by design.</summary>
    public static bool TryNormalizeBase(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/";
        return true;
    }

    /// <summary>Renders the POSIX bootstrap: the base (shell-quoted) and one <c>OFFER_&lt;PLATFORM&gt;_{VERSION,URL,SHA256}</c>
    /// assignment per unix platform.</summary>
    public static string RenderUnix(string template, string baseUrl, DownloadsCatalog catalog)
    {
        var offers = new StringBuilder();
        foreach (var platform in UnixPlatforms)
        {
            var offer = OfferFor(catalog, baseUrl, platform);
            var key = "OFFER_" + platform.ToUpperInvariant().Replace('-', '_');
            offers.Append(key).Append("_VERSION=").Append(ShQuote(offer?.Version ?? "")).Append('\n');
            offers.Append(key).Append("_URL=").Append(ShQuote(offer?.Url ?? "")).Append('\n');
            offers.Append(key).Append("_SHA256=").Append(ShQuote(offer?.Sha256 ?? "")).Append('\n');
        }

        return template
            .Replace("{{BASE}}", ShQuote(baseUrl), StringComparison.Ordinal)
            .Replace("{{OFFERS}}", offers.ToString().TrimEnd('\n'), StringComparison.Ordinal);
    }

    /// <summary>Renders the PowerShell bootstrap: base + the <c>win-x64</c> offer (empty strings when none is published).</summary>
    public static string RenderWindows(string template, string baseUrl, DownloadsCatalog catalog)
    {
        var offer = OfferFor(catalog, baseUrl, "win-x64");
        return template
            .Replace("{{BASE}}", PsQuote(baseUrl), StringComparison.Ordinal)
            .Replace("{{VERSION}}", PsQuote(offer?.Version ?? ""), StringComparison.Ordinal)
            .Replace("{{URL}}", PsQuote(offer?.Url ?? ""), StringComparison.Ordinal)
            .Replace("{{SHA256}}", PsQuote(offer?.Sha256 ?? ""), StringComparison.Ordinal);
    }

    /// <summary>The newest offer for a platform from the current catalog — the same rule clients apply on an update check.</summary>
    public static UpdateOffer? OfferFor(DownloadsCatalog catalog, string baseUrl, string platform)
    {
        var manifest = new DownloadsManifest { Latest = catalog.Latest?.Version, Versions = [.. catalog.Versions] };
        return UpdateOffers.SelectOffer(manifest, baseUrl, platform, currentVersion: "");
    }

    /// <summary>POSIX single-quote escaping: every value is embedded as <c>'…'</c>, an embedded quote becomes <c>'\''</c>.</summary>
    internal static string ShQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>PowerShell single-quote escaping: an embedded quote is doubled.</summary>
    internal static string PsQuote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
