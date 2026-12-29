using System.Net.Http;
using IdNet.Client.Droid;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Android join import's error mapping, the pure half (#106 mapping, #220 extension): known sentences map,
/// readable text passes, and the transport guard's rejection reaches the toast VERBATIM (AC5 — "the same human-readable
/// sentence through its message mapping"). Joined to this assembly like JoinConfirm.cs; the dialog itself is a device
/// manual check.</summary>
public class JoinErrorsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Transport_Guard_Rejection_Reaches_The_User_Verbatim()
    {
        var ex = await Record.ExceptionAsync(() => ClientConfig.FetchAsync("http://203.0.113.10:8787/join/tok/config"));
        Assert.NotNull(ex); // precondition: the guard really is what refused
        Assert.StartsWith(ClientConfig.InsecureHttpPrefix, ex!.Message, StringComparison.Ordinal);

        Assert.Equal(ex.Message, JoinErrors.Explain(ex)); // the mapping maps it to itself — the toast shows the sentence untouched
        Assert.Contains("https://", JoinErrors.Explain(ex)); // names the fix…
        Assert.Contains("--allow-insecure-config-url", JoinErrors.Explain(ex)); // …and the escape hatch, exactly as the guard wrote them
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Timeout_Sentences_Become_The_Friendly_Timeout_Line()
    {
        Assert.Equal(JoinErrors.TimeoutLine, JoinErrors.Explain(new OperationCanceledException())); // the CancelAfter path
        Assert.Equal(JoinErrors.TimeoutLine, JoinErrors.Explain(new Exception("fetching the config timed out after 20s from http://h:8787/join/<redacted>")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Expired_Link_Stays_Verbatim_And_Readable_Unknown_Text_Passes()
    {
        const string expired = "join link is expired, already used, or unknown — generate a new one in the server web ui";
        Assert.Equal(expired, JoinErrors.Explain(new Exception(expired))); // verbatim, like FetchAsync wrote it for a 404
        Assert.Equal("server says the profile store is full", JoinErrors.Explain(new Exception("server says the profile store is full"))); // readable unknown text is kept
        Assert.Equal("could not reach the server — check the connection and tap the link again",
            JoinErrors.Explain(new HttpRequestException("connect refused"))); // a raw socket error never ships — the friendly line replaces it
        Assert.Equal("import failed — check the server address and try again", JoinErrors.Explain(new Exception(""))); // empty message → the generic line
    }
}
