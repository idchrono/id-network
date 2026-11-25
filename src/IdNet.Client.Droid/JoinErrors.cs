using IdNet.Core.Coordination;

namespace IdNet.Client.Droid;

/// <summary>The join import's failure mapping, the stable-prefix idiom connectErrors.ts uses (#106): the sentences
/// <see cref="ClientConfig.FetchAsync"/> writes for known failures become friendlier lines, the #220 transport-guard
/// rejection reaches the user verbatim (it was written to be read as-is), unknown-but-readable text (the server's own
/// 4xx explanations) is kept, and an empty message falls back to a generic line — never a raw stack trace.
/// Deliberately Android-free (the JoinConfirm pattern, #211): the dialog stays in <see cref="JoinActivity"/>, the
/// wording runs on the host test runner.</summary>
public static class JoinErrors
{
    public const string TimeoutLine = "server did not answer in time — check the connection and tap the link again";

    /// <summary>The line the join toast shows for import failure <paramref name="ex"/>.</summary>
    public static string Explain(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return TimeoutLine; // reached only via CancelAfter — Back funnels through CancelImport, guarded upstream
        }

        var m = ex.Message ?? "";
        if (m.StartsWith("fetching the config timed out", StringComparison.Ordinal))
        {
            return TimeoutLine;
        }

        if (m.StartsWith("join link is expired", StringComparison.Ordinal))
        {
            return m; // already the human-readable sentence FetchAsync wrote for a 404
        }

        if (m.StartsWith(ClientConfig.InsecureHttpPrefix, StringComparison.Ordinal))
        {
            return m; // #220: already human-readable — the toast keeps the guard's own sentence
        }

        if (ex is System.Net.Http.HttpRequestException)
        {
            return "could not reach the server — check the connection and tap the link again";
        }

        return string.IsNullOrWhiteSpace(m) ? "import failed — check the server address and try again" : m;
    }
}
