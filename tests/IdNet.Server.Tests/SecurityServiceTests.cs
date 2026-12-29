using System.Reflection;
using System.Text.Json;
using IdNet.Core.Logging;
using IdNet.Core.Security;
using IdNet.Server;
using Xunit;

namespace IdNet.Tests;

/// <summary>Web-admin 2FA state owner (plan server-web-2fa-totp, task 02): security.json persistence round-trips with the
/// secret confined to its one base32 field, the setup→confirm→disable lifecycle including every refusal path, session
/// create/validate/slide/expiry/cap under a fake clock, the atomic per-source login lockout on SecurityService's own
/// thresholds, and the #314 login second factor: sessions dropped on confirm, the replay guard and the code budget.</summary>
public class SecurityServiceTests : IDisposable
{
    // Unique data dir per test class run; services are constructed against files here like Program.cs does at boot.
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "idnet-security-tests-" + Guid.NewGuid().ToString("N"));

    public SecurityServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Controllable wall clock so sliding TTLs and lockout windows expire deterministically, never by sleeping.</summary>
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Get() => Now;
        public void Advance(TimeSpan d) => Now += d;
    }

    private static string CodeFor(string secretBase32, DateTimeOffset at)
    {
        Assert.True(Totp.TryBase32Decode(secretBase32, out var secret));
        return Totp.Code(secret, at.ToUnixTimeSeconds());
    }

    /// <summary>A 6-digit code guaranteed to fail right now: differs from every value inside the ±1-step accept window
    /// (a hardcoded "wrong" literal would be right ~1 in a million runs and flake).</summary>
    private static string WrongCodeAt(string secretBase32, DateTimeOffset at)
    {
        var live = new HashSet<string>
        {
            CodeFor(secretBase32, at - TimeSpan.FromSeconds(30)),
            CodeFor(secretBase32, at),
            CodeFor(secretBase32, at + TimeSpan.FromSeconds(30)),
        };
        for (int i = 0; ; i++)
        {
            var candidate = i.ToString("D6");
            if (!live.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private string PathFor(string name) => Path.Combine(_dir, name);

    // ---- persistence ---------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_File_Loads_Disabled_And_Nothing_Is_Written_Until_A_Change()
    {
        var path = PathFor("security.json");
        var svc = new SecurityService(path);
        Assert.False(svc.Enabled);
        Assert.False(File.Exists(path)); // a fresh install stays file-free until the first real state change
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Confirmed_State_Survives_Reload_And_The_Secret_Rides_Only_In_Its_Base32_Field()
    {
        var path = PathFor("security.json");
        var clock = new FakeClock();
        Assert.False(new SecurityService(path).Enabled); // sanity: nothing confirmed on disk yet

        // Confirm through a service whose clock we control so the code matches; then reload from disk.
        var svc = new SecurityService(path, clock.Get);
        var (setup, _) = svc.Setup();
        Assert.True(svc.Confirm(CodeFor(setup, clock.Now)));
        Assert.True(svc.Enabled);

        var raw = File.ReadAllText(path);
        using var doc = System.Text.Json.JsonDocument.Parse(raw);
        var props = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "enabled", "secretBase32" }, props); // exactly two fields — no token, no codes, no extras
        Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(setup, doc.RootElement.GetProperty("secretBase32").GetString()); // the secret rides only as its base32 field

        var reloaded = new SecurityService(path, clock.Get); // load-from-disk at construction, like Program.cs at boot
        Assert.True(reloaded.Enabled);
        Assert.True(reloaded.Disable(CodeFor(setup, clock.Now))); // the loaded secret validates like the original
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disable_Erases_The_Secret_From_Disk_And_Reload_Shows_Disabled()
    {
        var path = PathFor("security.json");
        var clock = new FakeClock();
        var svc = new SecurityService(path, clock.Get);
        var (setup, _) = svc.Setup();
        Assert.True(svc.Confirm(CodeFor(setup, clock.Now)));

        Assert.True(svc.Disable(CodeFor(setup, clock.Now)));
        var raw = File.ReadAllText(path);
        using var doc = System.Text.Json.JsonDocument.Parse(raw);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("secretBase32", out _)); // erased, not merely flagged off
        Assert.DoesNotContain(setup, raw);                                   // the literal secret is gone from the file

        Assert.False(new SecurityService(path).Enabled);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp")); // #532: atomic tmp+move leaves no scratch — glob-pinned like #442, the writer's temp now carries a random suffix
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Corrupt_File_Fails_Closed_With_A_Load_Error()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, "{ this is not json");
        var lines = new List<string>();
        var svc = new SecurityService(path, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        Assert.True(svc.Enabled); // gate stays up — the fail-open is gone (#439)
        Assert.Equal("not valid JSON", svc.LoadError);
        Assert.Contains(lines, l => l.StartsWith("Error:") && l.Contains("not valid JSON"));
        Assert.DoesNotContain(lines, l => l.Contains("{ this is not json")); // no file bytes in the log
        Assert.False(svc.TryAcceptLoginCode("123456", tokenOk: true)); // no code is accepted, even with the right token
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Enabled_Without_Decodable_Secret_Fails_Closed()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, """{"enabled":true,"secretBase32":"!!!"}""");
        var lines = new List<string>();
        var svc = new SecurityService(path, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        Assert.True(svc.Enabled); // gate stays up (#439)
        Assert.Equal("enabled without a decodable secret", svc.LoadError);
        Assert.Contains(lines, l => l.StartsWith("Error:") && l.Contains("enabled without a decodable secret"));
        Assert.False(svc.TryAcceptLoginCode("123456", tokenOk: true)); // the token alone must not open the gate
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Empty_File_Fails_Closed()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, ""); // zero-length file after a crash
        var lines = new List<string>();
        var svc = new SecurityService(path, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        Assert.True(svc.Enabled); // gate stays up (#439)
        Assert.Equal("empty", svc.LoadError);
        Assert.Contains(lines, l => l.StartsWith("Error:") && l.Contains("empty"));
        Assert.False(svc.TryAcceptLoginCode("123456", tokenOk: true)); // the token alone must not open the gate
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unreadable_File_Fails_Closed()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // no POSIX mode bits on Windows — the "service user cannot read it" state is built with chmod (the suite's host is Linux; the production analogue is a file that lost its read permission)
        }

        var path = PathFor("security.json");
        File.WriteAllText(path, "{}");
        var lines = new List<string>();
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None); // 000 (#439): the file exists but the service user cannot read it

            try
            {
                File.ReadAllText(path);
                return; // the OS still lets this process read it (root runner / mode bits not enforced) — the denied read cannot be produced here
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { /* precondition holds: the read is refused */ }

            var svc = new SecurityService(path, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
            Assert.True(svc.Enabled); // gate stays up (#439)
            Assert.StartsWith("unreadable:", svc.LoadError);
            Assert.Single(lines, l => l.StartsWith("Error:") && l.Contains("unreadable")); // exactly one Error line, naming the class
            Assert.DoesNotContain(lines, l => l.Contains("{}")); // no file bytes in the log
            Assert.False(svc.TryAcceptLoginCode("123456", tokenOk: true)); // no code is accepted, even with the right token
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); // restore so the temp dir cleanup is not surprised
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Null_Document_Fails_Closed()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, "null"); // the literal JSON null: it parses, but deserializes to a null document (#439)
        var lines = new List<string>();
        var svc = new SecurityService(path, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        Assert.True(svc.Enabled); // gate stays up (#439)
        Assert.Equal("empty", svc.LoadError);
        Assert.Contains(lines, l => l.StartsWith("Error:") && l.Contains("empty"));
        Assert.False(svc.TryAcceptLoginCode("123456", tokenOk: true)); // the token alone must not open the gate
    }

    // ---- TOTP lifecycle --------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Confirm_Enable_And_Setup_Refuses_While_Enabled()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        Assert.False(svc.Enabled);
        Assert.False(svc.HasPendingSetup);

        var (secretB32, uri) = svc.Setup();
        Assert.True(svc.HasPendingSetup);
        Assert.Matches("^[A-Z2-7]{32}$", secretB32); // 20 bytes → unpadded base32
        Assert.StartsWith("otpauth://totp/", uri);
        Assert.Contains($"secret={secretB32}", uri);
        Assert.False(svc.Enabled); // setup alone changes nothing — the plan demands confirm-gated enablement

        var requeue = svc.Setup(); // pending may be re-minted while still disabled (walk-away-and-retry)
        Assert.NotEqual(secretB32, requeue.SecretBase32);
        Assert.True(svc.Confirm(CodeFor(requeue.SecretBase32, clock.Now)));
        Assert.True(svc.Enabled);
        Assert.False(svc.HasPendingSetup);
        Assert.Throws<InvalidOperationException>(() => svc.Setup()); // must disable first, never swap a live secret silently
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Confirm_Without_Setup_And_Wrong_Confirm_Code_Leave_Disabled()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        Assert.False(svc.Confirm("123456"));      // nothing pending to confirm
        Assert.False(svc.Confirm(null));

        var (secretB32, _) = svc.Setup();
        Assert.False(svc.Confirm(WrongCodeAt(secretB32, clock.Now))); // wrong code…
        Assert.False(svc.Enabled);                 // …changes nothing…
        Assert.True(svc.HasPendingSetup);           // …and the operator may retry within their window
        Assert.True(svc.Confirm(CodeFor(secretB32, clock.Now)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disable_Requires_A_Currently_Valid_Code()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (secretB32, _) = svc.Setup();
        Assert.True(svc.Confirm(CodeFor(secretB32, clock.Now)));

        Assert.False(svc.Disable(null));
        Assert.False(svc.Disable(WrongCodeAt(secretB32, clock.Now))); // wrong code keeps 2FA on
        Assert.True(svc.Enabled);

        clock.Advance(TimeSpan.FromSeconds(61)); // two steps out of the ±1 grace window
        Assert.False(svc.Disable(CodeFor(secretB32, clock.Now - TimeSpan.FromSeconds(61))));
        Assert.True(svc.Enabled);

        Assert.True(svc.Disable(CodeFor(secretB32, clock.Now)));
        Assert.False(svc.Enabled);
        Assert.False(svc.Disable(CodeFor(secretB32, clock.Now))); // already disabled → nothing to disable
    }

    // ---- sessions ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Session_Create_Validate_Slide_And_Idle_Expiry()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (token, expiresAt) = svc.CreateSession("10.0.0.1");

        Assert.Matches("^[A-Za-z0-9_-]+$", token); // url-safe: safe in a ?session= query for SSE
        Assert.Equal(clock.Now + SecurityService.SessionTtl, expiresAt);
        Assert.True(svc.ValidateSession(token));

        clock.Advance(SecurityService.SessionTtl - TimeSpan.FromMinutes(1)); // 29 min idle…
        Assert.True(svc.ValidateSession(token));                              // …still live, and slides expiry

        clock.Advance(SecurityService.SessionTtl - TimeSpan.FromSeconds(1));  // another 29:59 without activity…
        Assert.True(svc.ValidateSession(token));                              // the slide kept it alive past original TTL

        clock.Advance(SecurityService.SessionTtl + TimeSpan.FromSeconds(1));  // now truly idle beyond the window
        Assert.False(svc.ValidateSession(token));
        Assert.DoesNotContain(token, CollectStringsInMemory(svc));            // the raw token is nowhere inside the service
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Empty_And_Null_Tokens_Are_Refused()
    {
        var svc = new SecurityService();
        Assert.False(svc.ValidateSession(null));
        Assert.False(svc.ValidateSession(""));
        Assert.False(svc.ValidateSession("definitely-not-a-session-token"));
        Assert.Equal(0, svc.ActiveSessions);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_Removes_Expired_Sessions()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        svc.CreateSession("a");
        svc.CreateSession("b");
        Assert.Equal(2, svc.ActiveSessions);

        clock.Advance(SecurityService.SessionTtl + TimeSpan.FromSeconds(1));
        svc.Sweep();
        Assert.Equal(0, svc.ActiveSessions); // freed from RAM, not merely reported dead
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cap_Evicts_The_Earliest_Expiry_Not_The_Freshest()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (firstToken, _) = svc.CreateSession("first");
        string lastToken = "";
        for (int i = 0; i < SecurityService.MaxSessions - 1; i++) // fill to exactly the cap
        {
            clock.Advance(TimeSpan.FromMilliseconds(1)); // distinct expiries so eviction order is total
            (lastToken, _) = svc.CreateSession("filler");
        }

        Assert.Equal(SecurityService.MaxSessions, svc.ActiveSessions);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var (newcomer, _) = svc.CreateSession("over-cap"); // one over: the earliest-expiry session pays
        Assert.Equal(SecurityService.MaxSessions, svc.ActiveSessions);
        Assert.False(svc.ValidateSession(firstToken));
        Assert.True(svc.ValidateSession(lastToken));
        Assert.True(svc.ValidateSession(newcomer));
    }

    // ---- lockout ------------------------------------------------------------------------------------

    /// <summary>One whole failed login attempt from <paramref name="source"/>: admitted, then ended as a failure.</summary>
    private static void FailLogin(SecurityService svc, string source)
    {
        Assert.True(svc.TryBeginLogin(source));
        svc.EndLogin(source, success: false);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lockout_Trips_At_The_Fifth_Failure_And_Releases_After_The_Duration()
    {
        var clock = new FakeClock();
        var lines = new List<string>();
        var svc = new SecurityService(clock: clock.Get, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            FailLogin(svc, "1.2.3.4"); // each admission proves the source was still open before this failure
        }

        Assert.False(svc.TryBeginLogin("1.2.3.4")); // the 5th within the window tripped it
        Assert.Single(lines, l => l.StartsWith("Warn:") && l.Contains("1.2.3.4 locked out"));
        Assert.True(svc.TryBeginLogin("9.9.9.9")); // per-source: other addresses unaffected
        svc.EndLogin("9.9.9.9", success: true);

        clock.Advance(SecurityService.LockoutDuration - TimeSpan.FromSeconds(1));
        Assert.False(svc.TryBeginLogin("1.2.3.4")); // still inside the penalty
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(svc.TryBeginLogin("1.2.3.4")); // exactly LockoutDuration after the trip, the source is free again
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Attempts_From_One_Source_Are_Admitted_At_Most_Five_At_A_Time()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            Assert.True(svc.TryBeginLogin("7.7.7.7")); // five parallel logins still in flight…
        }

        Assert.False(svc.TryBeginLogin("7.7.7.7")); // …and the sixth is refused before anything is compared
        Assert.True(svc.TryBeginLogin("8.8.8.8")); // the in-flight count is per source

        clock.Advance(SecurityService.LockoutWindow + TimeSpan.FromSeconds(1)); // slow requests outlive the window…
        svc.Sweep();
        Assert.False(svc.TryBeginLogin("7.7.7.7")); // …yet the stale-source sweep keeps an entry with attempts in flight

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            svc.EndLogin("7.7.7.7", success: false); // all five fail: the fifth trips the lockout
        }

        Assert.False(svc.TryBeginLogin("7.7.7.7"));

        // Failures in the window and attempts in flight share one threshold: four failures leave room for exactly one.
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            FailLogin(svc, "6.6.6.6");
        }

        Assert.True(svc.TryBeginLogin("6.6.6.6"));
        Assert.False(svc.TryBeginLogin("6.6.6.6"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Success_Resets_The_Failure_History()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            FailLogin(svc, "5.6.7.8");
        }

        Assert.True(svc.TryBeginLogin("5.6.7.8"));
        svc.EndLogin("5.6.7.8", success: true); // operator logged in: history wiped…
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            FailLogin(svc, "5.6.7.8"); // …so this second burst stays under threshold too
        }

        FailLogin(svc, "5.6.7.8"); // and the 5th of the fresh window still gets admitted, then trips normally
        Assert.False(svc.TryBeginLogin("5.6.7.8"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Success_Keeps_The_In_Flight_Count_Of_Concurrent_Attempts()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        FailLogin(svc, "3.3.3.3"); // one failure in the window…
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            Assert.True(svc.TryBeginLogin("3.3.3.3")); // …plus four attempts in flight fill the threshold
        }

        svc.EndLogin("3.3.3.3", success: true); // one of them succeeds: the failure goes, three stay in flight
        Assert.True(svc.TryBeginLogin("3.3.3.3")); // room for exactly the two the success freed…
        Assert.True(svc.TryBeginLogin("3.3.3.3"));
        Assert.False(svc.TryBeginLogin("3.3.3.3")); // …never a sixth evaluation beside the five in flight

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            svc.EndLogin("3.3.3.3", success: true); // all finish: the entry goes once nothing is in flight
        }

        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            Assert.True(svc.TryBeginLogin("3.3.3.3")); // a clean slate admits a full five again
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Failures_Older_Than_The_Window_Stop_Counting()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            FailLogin(svc, "4.4.4.4");
        }

        clock.Advance(SecurityService.LockoutWindow + TimeSpan.FromSeconds(1)); // sliding window slides past them all
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            FailLogin(svc, "4.4.4.4"); // a fresh window's worth stays under the threshold
        }

        Assert.True(svc.TryBeginLogin("4.4.4.4"));
    }

    // ---- login second factor: replay guard and code budget (#314) ---------------------------------------

    /// <summary>A service with 2FA confirmed at the clock's current time; returns the base32 secret and the confirm code.</summary>
    private static (string SecretB32, string ConfirmCode) Enable(SecurityService svc, FakeClock clock)
    {
        var (secretB32, _) = svc.Setup();
        var code = CodeFor(secretB32, clock.Now);
        Assert.True(svc.Confirm(code));
        return (secretB32, code);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Confirm_Drops_Every_Session_Minted_While_Two_Factor_Was_Off()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        Assert.True(svc.TryAcceptLoginCode(null, tokenOk: true)); // 2FA off: the token alone logs in…
        var (preEnable, _) = svc.CreateSession("10.0.0.1");
        Assert.True(svc.ValidateSession(preEnable));

        Enable(svc, clock);

        Assert.False(svc.ValidateSession(preEnable)); // …but that session dies the moment the gate goes up
        Assert.Equal(0, svc.ActiveSessions);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Token_Only_Login_Accepted_Before_Confirm_Mints_No_Session_After_It()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        Assert.True(svc.TryAcceptLoginCode(null, tokenOk: true, out var epoch)); // 2FA off: accepted on the token alone…

        Enable(svc, clock); // …then Confirm runs before that login creates its session

        Assert.Null(svc.TryCreateSession("10.0.0.1", epoch)); // the stale acceptance mints nothing
        Assert.Equal(0, svc.ActiveSessions);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Login_Accepted_Under_The_Current_Epoch_Still_Mints_Its_Session()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (secretB32, _) = Enable(svc, clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now), tokenOk: true, out var epoch));

        var created = svc.TryCreateSession("10.0.0.1", epoch); // nothing ran in between: the session is minted
        Assert.NotNull(created);
        Assert.True(svc.ValidateSession(created.Value.Token));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Login_Code_Is_Accepted_Once_And_Only_A_Newer_Step_Logs_In_Again()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (secretB32, confirmCode) = Enable(svc, clock);

        Assert.True(svc.TryAcceptLoginCode(confirmCode, tokenOk: true)); // the confirm code is not spent by confirming…
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(svc.TryAcceptLoginCode(confirmCode, tokenOk: true)); // …but a login spends it: a replay is refused

        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.True(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now), tokenOk: true)); // the next step's code works
        Assert.False(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now - TimeSpan.FromSeconds(30)), tokenOk: true)); // an older step, though still in the ±1 window, does not
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disable_Refuses_A_Code_A_Login_Already_Used()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        var (secretB32, _) = Enable(svc, clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        var used = CodeFor(secretB32, clock.Now);
        Assert.True(svc.TryAcceptLoginCode(used, tokenOk: true));

        Assert.False(svc.Disable(used)); // a sniffed login code cannot turn 2FA off
        Assert.True(svc.Enabled);
        Assert.True(svc.Disable(CodeFor(secretB32, clock.Now + TimeSpan.FromSeconds(30)))); // the next step's code can
        Assert.False(svc.Enabled);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ten_Wrong_Codes_With_The_Right_Token_Suspend_Code_Checks_For_Fifteen_Minutes()
    {
        var clock = new FakeClock();
        var lines = new List<string>();
        var svc = new SecurityService(clock: clock.Get, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        var (secretB32, _) = Enable(svc, clock);
        var wrong = WrongCodeAt(secretB32, clock.Now);

        for (int i = 0; i < SecurityService.CodeFailureBudget - 1; i++)
        {
            Assert.False(svc.TryAcceptLoginCode(wrong, tokenOk: true));
        }

        Assert.DoesNotContain(lines, l => l.StartsWith("Warn:")); // nine spent: the budget still holds
        Assert.False(svc.TryAcceptLoginCode(wrong, tokenOk: true)); // the tenth spends it
        Assert.False(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now), tokenOk: true)); // even the right code is refused now
        Assert.False(svc.TryAcceptLoginCode(wrong, tokenOk: true)); // further misses during the suspension do not warn again

        var warn = Assert.Single(lines, l => l.StartsWith("Warn:"));
        Assert.Equal("Warn:[security] 10 logins with the correct admin token but a wrong code within 15 min — code checks suspended"
            + " for 15 min; the admin token is likely compromised: rotate it (<data>/web-token or IDNET_WEB_TOKEN) and restart", warn);

        clock.Advance(SecurityService.CodeSuspension - TimeSpan.FromSeconds(1));
        Assert.False(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now), tokenOk: true));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(svc.TryAcceptLoginCode(CodeFor(secretB32, clock.Now), tokenOk: true)); // suspension over
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Wrong_Token_Neither_Spends_The_Budget_Nor_Uses_Up_A_Code()
    {
        var clock = new FakeClock();
        var lines = new List<string>();
        var svc = new SecurityService(clock: clock.Get, log: (lvl, msg) => lines.Add($"{lvl}:{msg}"));
        var (secretB32, _) = Enable(svc, clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        var wrong = WrongCodeAt(secretB32, clock.Now);
        var live = CodeFor(secretB32, clock.Now);

        for (int i = 0; i < 50; i++)
        {
            Assert.False(svc.TryAcceptLoginCode(wrong, tokenOk: false)); // anonymous guessing: far past the budget…
        }

        Assert.False(svc.TryAcceptLoginCode(live, tokenOk: false)); // …and an observed live code without the token

        Assert.True(svc.TryAcceptLoginCode(live, tokenOk: true)); // the operator still logs in, with that very code
        Assert.DoesNotContain(lines, l => l.StartsWith("Warn:"));
    }

    // ---- log hygiene ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Logs_Never_Leak_Secrets_Codes_Or_Session_Tokens()
    {
        var path = PathFor("security.json");
        var clock = new FakeClock();
        var lines = new List<string>();
        var svc = new SecurityService(path, clock.Get, (lvl, msg) => lines.Add(msg));

        var (secretB32, _) = svc.Setup();
        var goodCode = CodeFor(secretB32, clock.Now);
        svc.Confirm(WrongCodeAt(secretB32, clock.Now));       // refusals must not echo anything either
        Assert.True(svc.Confirm(goodCode));
        var (token, _) = svc.CreateSession("9.9.9.9");
        for (int i = 0; i < SecurityService.LockoutFailures; i++)
        {
            FailLogin(svc, "9.9.9.9");                  // trips the lockout warn
        }

        var wrongCode = WrongCodeAt(secretB32, clock.Now);
        for (int i = 0; i < SecurityService.CodeFailureBudget; i++)
        {
            svc.TryAcceptLoginCode(wrongCode, tokenOk: true); // trips the code-budget warn
        }

        Assert.Equal(2, lines.Count(l => l.StartsWith("[security]") && !l.Contains("enabled")));
        Assert.DoesNotContain(lines, l => l.Contains(secretB32));
        Assert.DoesNotContain(lines, l => l.Contains(token));
        Assert.DoesNotContain(lines, l => l.Contains(goodCode));
        Assert.DoesNotContain(lines, l => l.Contains(wrongCode));
    }

    // ---- --web-totp-reset recovery (task 04): SecurityService.ResetTotpState ---------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResetTotpState_Disables_And_Erases_Secret_From_An_Enabled_File()
    {
        var path = PathFor("reset-enabled.json");
        string secretB32;
        using (var svc = new SecurityService(path))
        {
            (secretB32, _) = svc.Setup();
            Assert.True(svc.Confirm(CodeFor(secretB32, DateTimeOffset.UtcNow)));
        }

        Assert.Contains("\"enabled\": true", File.ReadAllText(path)); // precondition: enabled with a stored secret

        Assert.True(SecurityService.ResetTotpState(path));

        var after = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(after);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("secretBase32", out _)); // the field is gone, not just blanked
        Assert.DoesNotContain(secretB32, after);
        using var reopened = new SecurityService(path);
        Assert.False(reopened.Enabled); // next boot starts token-only
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResetTotpState_Without_A_File_Is_A_Noop()
    {
        var path = PathFor("reset-missing.json");
        Assert.False(SecurityService.ResetTotpState(path)); // nothing to reset…
        Assert.False(File.Exists(path));                     // …and nothing gets written for the flag alone
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResetTotpState_On_Disabled_Or_Corrupt_File_Leaves_A_Clean_Disabled_State()
    {
        var disabledPath = PathFor("reset-disabled.json");
        File.WriteAllText(disabledPath, "{\n  \"enabled\": false\n}\n");
        Assert.True(SecurityService.ResetTotpState(disabledPath)); // idempotent: re-running the flag stays a success
        using (var svc = new SecurityService(disabledPath))
        {
            Assert.False(svc.Enabled);
        }

        var corruptPath = PathFor("reset-corrupt.json");
        File.WriteAllText(corruptPath, "not json at all {{{"); // even an unreadable file ends erased-and-disabled
        Assert.True(SecurityService.ResetTotpState(corruptPath));
        using var reopened = new SecurityService(corruptPath);
        Assert.False(reopened.Enabled);
        Assert.Contains("\"enabled\": false", File.ReadAllText(corruptPath));
    }

    /// <summary>Harvest every string reachable from the service's private instance state — proves session tokens exist only
    /// in hashed form inside the store (the plaintext token lives solely with the caller).</summary>
    private static List<string> CollectStringsInMemory(object root)
    {
        var strings = new List<string>();
        var seen = new HashSet<object>();
        var queue = new Queue<object>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var obj = queue.Dequeue();
            bool firstVisit;
            try
            {
                firstVisit = seen.Add(obj); // reference identity: cycles terminate, each object walked once
            }
            catch (Exception)
            {
                continue; // framework internals whose identity hash throws hold no session token
            }

            if (obj is null || !firstVisit)
            {
                continue;
            }

            if (obj is string s)
            {
                strings.Add(s);
                continue;
            }

            foreach (var f in obj.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                object? value;
                try
                {
                    value = f.GetValue(obj);
                }
                catch (Exception)
                {
                    continue; // framework internals we cannot read are not our token anyway
                }

                switch (value)
                {
                    case null:
                        break;
                    case System.Collections.IEnumerable items when value is not string:
                        try
                        {
                            foreach (var item in items) // dictionary keys/values land here too
                            {
                                if (item is not null)
                                {
                                    queue.Enqueue(item);
                                }
                            }
                        }
                        catch (Exception)
                        {
                            continue; // framework internals we cannot enumerate are not our token anyway
                        }

                        break;
                    default:
                        if (!value.GetType().IsValueType)
                        {
                            queue.Enqueue(value);
                        }

                        break;
                }
            }
        }

        return strings;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Persisted_File_Is_Born_0600_And_A_Planted_Loose_Tmp_Cannot_Keep_Its_Mode()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX modes only
        }

        var path = PathFor("security.json");
        var clock = new FakeClock();
        var secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.WriteAllText(path + ".tmp", "planted"); // #211: an attacker plants a readable tmp the writer could adopt
        File.SetUnixFileMode(path + ".tmp", secret | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // 0644

        var svc = new SecurityService(path, clock.Get);
        var (setup, _) = svc.Setup();
        Assert.True(svc.Confirm(CodeFor(setup, clock.Now))); // the persist

        Assert.Equal(secret, File.GetUnixFileMode(path)); // final file born 0600 — the planted 0644 temp was never adopted (#442: it survives as debris the *.tmp reclaimer owns)
    }
}
