namespace IdNet.Client.Droid;

/// <summary>The confirmation the join deep link shows BEFORE the fetch that consumes the one-time token (#211):
/// any web page can fire <c>idnet://join?url=…</c>, and the fetch burns the token, so the user confirms the named
/// target host first — a confirmation disguised as a join becomes visible while the link is still unspent.
/// Deliberately carries no Android types so it links into the host test suite (the ApkUpdate.cs / DownloadBridge.cs
/// pattern); <c>JoinActivity</c> owns the dialog itself.</summary>
public static class JoinConfirm
{
    /// <summary>The dialog message body: the exact host (and non-default port) the token would be sent to, plus the
    /// one-time nature of the link — the reason the confirmation precedes the fetch instead of following it.</summary>
    public static string Body(string url) =>
        $"the link points at\n\n{HostOf(url)}\n\njoining sends the one-time link to that server — cancel keeps it usable, tap it again to retry.";

    /// <summary>The URL's host with its port when non-default (host:port matters: a look-alike server can run anywhere).
    /// An unparseable URL falls back to the raw string — the line names the target for the human, the fetch itself still
    /// fails through the existing readable-error path.</summary>
    public static string HostOf(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u)
            && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.Host.Length > 0)
        {
            return u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
        }

        return url;
    }
}
