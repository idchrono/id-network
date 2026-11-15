using System.Reflection;
using System.Text.Json;
using IdNet.Core.Logging;
using IdNet.Core.Security;
using IdNet.Server;
using Xunit;

namespace IdNet.Tests;

/// <summary>Web-admin 2FA state owner (plan server-web-2fa-totp, task 02): security.json persistence round-trips with the
/// secret confined to its one base32 field, the setup→confirm→disable lifecycle including every refusal path, session
/// create/validate/slide/expiry/cap under a fake clock, and per-source login lockout mirroring Socks5Server's thresholds.</summary>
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

    [Fact]
    public void Missing_File_Loads_Disabled_And_Nothing_Is_Written_Until_A_Change()
    {
        var path = PathFor("security.json");
        var svc = new SecurityService(path);
        Assert.False(svc.Enabled);
        Assert.False(File.Exists(path)); // a fresh install stays file-free until the first real state change
    }

    [Fact]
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

    [Fact]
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
        Assert.False(File.Exists(path + ".tmp")); // atomic tmp+move leaves no scratch behind
    }

    [Fact]
    public void Corrupt_File_Fails_Soft_To_Disabled()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, "{ this is not json");
        var warnings = new List<string>();
        var svc = new SecurityService(path, log: (lvl, msg) => warnings.Add($"{lvl}:{msg}"));
        Assert.False(svc.Enabled);
        Assert.Contains(warnings, w => w.StartsWith("Warn:"));
    }

    [Fact]
    public void Enabled_Without_Decodable_Secret_Loads_Disabled()
    {
        var path = PathFor("security.json");
        File.WriteAllText(path, """{"enabled":true,"secretBase32":"!!!"}""");
        Assert.False(new SecurityService(path).Enabled); // a gate with no code can never open — refuse to arm it
    }

    // ---- TOTP lifecycle --------------------------------------------------------------------------

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public void Unknown_Empty_And_Null_Tokens_Are_Refused()
    {
        var svc = new SecurityService();
        Assert.False(svc.ValidateSession(null));
        Assert.False(svc.ValidateSession(""));
        Assert.False(svc.ValidateSession("definitely-not-a-session-token"));
        Assert.Equal(0, svc.ActiveSessions);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public void Lockout_Trips_At_The_Fifth_Failure_And_Releases_After_The_Duration()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            svc.RecordFailure("1.2.3.4");
            Assert.False(svc.IsLockedOut("1.2.3.4")); // under threshold stays open
        }

        svc.RecordFailure("1.2.3.4"); // the 5th within the window trips it
        Assert.True(svc.IsLockedOut("1.2.3.4"));
        Assert.False(svc.IsLockedOut("9.9.9.9")); // per-source: other addresses unaffected

        clock.Advance(SecurityService.LockoutDuration - TimeSpan.FromSeconds(1));
        Assert.True(svc.IsLockedOut("1.2.3.4")); // still inside the penalty — nothing a login attempt can do "while active"
        // changes that verdict short of waiting or succeeding elsewhere: IsLockedOut is the sole gate and says locked.
        svc.RecordFailure("1.2.3.4");            // failures during lockout neither extend nor double-warn
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(svc.IsLockedOut("1.2.3.4")); // exactly LockoutDuration after the trip, the source is free again
    }

    [Fact]
    public void Success_Resets_The_Failure_History()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            svc.RecordFailure("5.6.7.8");
        }

        svc.RecordSuccess("5.6.7.8"); // operator logged in: history wiped…
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            svc.RecordFailure("5.6.7.8"); // …so this second burst stays under threshold too
        }

        Assert.False(svc.IsLockedOut("5.6.7.8"));
        svc.RecordFailure("5.6.7.8"); // and now the 5th of the fresh window trips normally
        Assert.True(svc.IsLockedOut("5.6.7.8"));
    }

    [Fact]
    public void Failures_Older_Than_The_Window_Stop_Counting()
    {
        var clock = new FakeClock();
        var svc = new SecurityService(clock: clock.Get);
        for (int i = 0; i < SecurityService.LockoutFailures - 1; i++)
        {
            svc.RecordFailure("4.4.4.4");
        }

        clock.Advance(SecurityService.LockoutWindow + TimeSpan.FromSeconds(1)); // sliding window slides past them all
        svc.RecordFailure("4.4.4.4");                                           // alone in its window → no lockout
        Assert.False(svc.IsLockedOut("4.4.4.4"));
    }

    // ---- log hygiene ---------------------------------------------------------------------------------

    [Fact]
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
            svc.RecordFailure("9.9.9.9");               // trips the lockout warn (the only thing logged here besides lifecycle)
        }

        Assert.DoesNotContain(lines, l => l.Contains(secretB32));
        Assert.DoesNotContain(lines, l => l.Contains(token));
        Assert.DoesNotContain(lines, l => l.Contains(goodCode));
    }

    // ---- --web-totp-reset recovery (task 04): SecurityService.ResetTotpState ---------------------

    [Fact]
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

    [Fact]
    public void ResetTotpState_Without_A_File_Is_A_Noop()
    {
        var path = PathFor("reset-missing.json");
        Assert.False(SecurityService.ResetTotpState(path)); // nothing to reset…
        Assert.False(File.Exists(path));                     // …and nothing gets written for the flag alone
    }

    [Fact]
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

    [Fact]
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

        Assert.Equal(secret, File.GetUnixFileMode(path)); // final file born 0600
        Assert.False(File.Exists(path + ".tmp")); // the planted tmp is deleted, not truncated in place
    }
}
