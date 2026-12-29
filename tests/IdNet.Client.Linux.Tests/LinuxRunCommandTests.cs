using System.ComponentModel;
using System.IO;
using IdNet.Client.Linux;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan linux-per-app-split-tunnel step 9: the <c>idnet-client-linux run &lt;desktop-id&gt; [-- cmd args]</c> fallback
/// launcher — Exec field-code stripping and quoting, the systemd-escape'd unit name (spike finding 6) and its round-trip through
/// <see cref="AppScopeName.TryParse"/>, argument parsing and the error paths. Process execution goes through a seam: nothing here
/// spawns <c>systemd-run</c>.</summary>
public sealed class LinuxRunCommandTests
{
    // ---- Exec → argv ---------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string[]> ExecCases => new()
    {
        { "firefox %u", ["firefox"] },
        { "/usr/bin/code --unity-launch %F", ["/usr/bin/code", "--unity-launch"] },
        { "gimp-2.10 %U", ["gimp-2.10"] },
        { "app %f %F %u %U %i %c %k", ["app"] }, // every spec field code dropped — no empty args left behind
        { "app %d %D %n %N %v %m", ["app"] },     // the deprecated ones too
        { "app --file=%f --name %c", ["app", "--file=", "--name"] }, // a code inside an argument drops only itself
        { "printf 100%% done", ["printf", "100%", "done"] },
        { "app %x", ["app", "%x"] }, // an unknown code is kept literally
        { "app 50%", ["app", "50%"] }, // a trailing lone '%'
        { "  spaced   out\targs  ", ["spaced", "out", "args"] },
        { "\"/opt/My App/bin/app\" --flag", ["/opt/My App/bin/app", "--flag"] },
        { "sh -c \"echo \\\"hi\\\" \\$HOME \\`x\\`\"", ["sh", "-c", "echo \"hi\" $HOME `x`"] },
        { "app --opt=\"a b\"c", ["app", "--opt=a bc"] }, // quoted part glued to unquoted chars stays one argument
        { "app \"\"", ["app", ""] },                      // an explicit empty quoted argument is kept
        { "app \"%u\"", ["app"] },                        // ...unless it only held a dropped field code
        { "app \"100%%\"", ["app", "100%"] },
        { @"app ""a\sb""", ["app", "a b"] },              // string-level escape \s → space (decoded before quoting)...
        { @"app a\sb", ["app", "a", "b"] },               // ...so unquoted it separates arguments like a real space
        { @"app ""C:\\\\dir""", ["app", @"C:\dir"] },     // spec: four backslashes in the file = one literal backslash in a quoted arg
        { "flatpak run --branch=stable --arch=x86_64 --command=firefox --file-forwarding org.mozilla.firefox @@u %u @@",
            ["flatpak", "run", "--branch=stable", "--arch=x86_64", "--command=firefox", "--file-forwarding", "org.mozilla.firefox", "@@u", "@@"] },
        { "env BAMF_DESKTOP_FILE_HINT=/var/lib/snapd/desktop/applications/firefox_firefox.desktop /snap/bin/firefox %u",
            ["env", "BAMF_DESKTOP_FILE_HINT=/var/lib/snapd/desktop/applications/firefox_firefox.desktop", "/snap/bin/firefox"] },
        { "app \"unterminated arg", ["app", "unterminated arg"] },
        { "%U", [] },
    };

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(ExecCases))]
    public void SplitExec_Strips_Field_Codes_And_Honours_Quoting(string exec, string[] expected) =>
        Assert.Equal(expected, RunCommand.SplitExec(exec));

    // ---- unit-name escaping + round-trip -------------------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("org.mozilla.firefox", "org.mozilla.firefox")] // systemd-escape leaves these unchanged (spike finding 6)
    [InlineData("firefox_firefox", "firefox_firefox")]
    [InlineData("my-app", @"my\x2dapp")]                       // '-' would collide with the separators
    [InlineData("org.gnome.Terminal", "org.gnome.Terminal")]
    [InlineData("a:b", "a:b")]
    [InlineData(".hidden", @"\x2ehidden")]                     // a leading '.' is escaped, later ones are not
    [InlineData("a.b.", "a.b.")]
    [InlineData("a b", @"a\x20b")]
    [InlineData(@"back\slash", @"back\x5cslash")]
    [InlineData("a/b", @"a\x2fb")]                             // deviation from systemd-escape ('/' → '-') so it round-trips
    [InlineData("café", @"caf\xc3\xa9")]                       // every UTF-8 byte of a non-ASCII char
    [InlineData("a@b", @"a\x40b")]
    public void EscapeId_Matches_SystemdEscape(string id, string expected) => Assert.Equal(expected, RunCommand.EscapeId(id));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void UnitName_Has_The_Idnet_Launcher_Escaped_Id_And_Suffix() =>
        Assert.Equal(@"app-idnet-my\x2dapp-0a1b2c3d.scope", RunCommand.UnitName("my-app", "0a1b2c3d"));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("org.mozilla.firefox")]
    [InlineData("firefox_firefox")]
    [InlineData("my-app")]
    [InlineData("gnome-system-monitor")]     // starts like a known launcher
    [InlineData("idnet")]
    [InlineData("kde-foo-1234")]             // ends like a random suffix
    [InlineData(".hidden.app")]
    [InlineData("org.telegram.desktop")]
    [InlineData("a b/c\\d@e")]
    [InlineData("café-ñ")]
    [InlineData("x")]
    public void UnitName_Round_Trips_Through_AppScopeName(string id)
    {
        foreach (var suffix in new[] { "0", "1234", "0a1b2c3d", "ffffffff" })
        {
            var unit = RunCommand.UnitName(id, suffix);
            Assert.Equal(id, AppScopeName.TryParse(unit));
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("bad\nid")]
    public void UnitName_Rejects_Ids_That_Cannot_Round_Trip(string id) =>
        Assert.Throws<ArgumentException>(() => RunCommand.UnitName(id, "1234"));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("12-34")] // a '-' in the suffix would split in the wrong place
    public void UnitName_Rejects_Bad_Suffixes(string suffix) =>
        Assert.Throws<ArgumentException>(() => RunCommand.UnitName("app", suffix));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void UnitName_Rejects_Names_Over_The_Systemd_Limit() =>
        Assert.Throws<ArgumentException>(() => RunCommand.UnitName(new string('-', 80), "1234")); // 80 × "\x2d" = 320 chars

    // ---- argument parsing ----------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseArgs_Id_Only()
    {
        var (id, cmd, err) = RunCommand.ParseArgs(["run", "org.mozilla.firefox"]);
        Assert.Null(err);
        Assert.Equal("org.mozilla.firefox", id);
        Assert.Null(cmd);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseArgs_Id_And_Explicit_Command()
    {
        var (id, cmd, err) = RunCommand.ParseArgs(["run", "my-app", "--", "cmd", "a", "b"]);
        Assert.Null(err);
        Assert.Equal("my-app", id);
        Assert.Equal(["cmd", "a", "b"], cmd);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("run")]                       // missing id
    [InlineData("run", "--", "cmd")]          // missing id before the command
    [InlineData("run", "")]
    [InlineData("run", "--bogus")]
    [InlineData("run", "id", "--")]           // nothing after --
    [InlineData("run", "id", "cmd", "a")]     // the command must come after --
    public void ParseArgs_Usage_Errors(params string[] args) => Assert.NotNull(RunCommand.ParseArgs(args).Error);

    // ---- the command end to end, behind the seams ----------------------------------------------------------------------------

    private sealed class Fake
    {
        public Dictionary<string, LinuxDesktopEntry> Entries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Env { get; } = new() { ["XDG_RUNTIME_DIR"] = "/run/user/1000" };
        public HashSet<string> Paths { get; } = [Path.Combine("/run/user/1000", "systemd", "private")];
        public List<IReadOnlyList<string>> Executed { get; } = [];
        public int ExitCode { get; set; }
        public bool Missing { get; set; } // systemd-run not installed
        public int Lookups { get; private set; }
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();

        public int Run(params string[] args) => RunCommand.Run(args, "idnet-client-linux", new RunCommand.Seams(
            id => { Lookups++; return Entries.GetValueOrDefault(id); },
            k => Env.GetValueOrDefault(k),
            Paths.Contains,
            argv =>
            {
                if (Missing)
                {
                    throw new Win32Exception(2, "No such file or directory");
                }

                Executed.Add(argv);
                return ExitCode;
            }), Out, Err);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Launches_The_Entry_Exec_In_An_Idnet_Scope_And_Passes_The_Exit_Code_Through()
    {
        var f = new Fake { ExitCode = 42 };
        f.Entries["my-app"] = new LinuxDesktopEntry("my-app", "My App", "\"/opt/My App/app\" --new-window %U", "/usr/share/applications/my-app.desktop");

        Assert.Equal(42, f.Run("run", "my-app"));

        var argv = Assert.Single(f.Executed);
        Assert.Equal(["systemd-run", "--user", "--scope", "--quiet"], argv.Take(4));
        var unitArg = argv[4];
        Assert.StartsWith(@"--unit=app-idnet-my\x2dapp-", unitArg);
        Assert.EndsWith(".scope", unitArg);
        Assert.Equal("my-app", AppScopeName.TryParse(unitArg["--unit=".Length..])); // the watcher maps the real name back
        Assert.Equal(["--", "/opt/My App/app", "--new-window"], argv.Skip(5));
        Assert.Equal("", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Uses_A_Fresh_Random_Suffix_Each_Time()
    {
        var f = new Fake();
        f.Run("run", "x", "--", "true");
        f.Run("run", "x", "--", "true");
        Assert.NotEqual(f.Executed[0][4], f.Executed[1][4]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_With_An_Explicit_Command_Does_Not_Need_A_Desktop_Entry()
    {
        var f = new Fake();
        Assert.Equal(0, f.Run("run", "org.mozilla.firefox", "--", "firefox", "--private-window", "%u"));
        Assert.Equal(0, f.Lookups);
        var argv = Assert.Single(f.Executed);
        Assert.Equal(["--", "firefox", "--private-window", "%u"], argv.Skip(5)); // an explicit command is passed verbatim
        Assert.Equal("org.mozilla.firefox", AppScopeName.TryParse(argv[4]["--unit=".Length..]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Uses_The_Canonical_Id_Of_The_Resolved_Entry()
    {
        var f = new Fake();
        f.Entries["firefox.desktop"] = new LinuxDesktopEntry("firefox", "Firefox", "firefox %u", "/usr/share/applications/firefox.desktop"); // as Find("firefox.desktop") resolves it
        Assert.Equal(0, f.Run("run", "firefox.desktop"));
        Assert.Equal("firefox", AppScopeName.TryParse(Assert.Single(f.Executed)[4]["--unit=".Length..]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Unknown_Id_Is_A_Clear_Error()
    {
        var f = new Fake();
        Assert.Equal(1, f.Run("run", "no.such.app"));
        Assert.Empty(f.Executed);
        Assert.Contains("no visible application with desktop-id 'no.such.app'", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Entry_Without_Exec_Is_A_Clear_Error()
    {
        var f = new Fake();
        f.Entries["dbus-only"] = new LinuxDesktopEntry("dbus-only", "D-Bus activated", null, "/usr/share/applications/dbus-only.desktop");
        Assert.Equal(1, f.Run("run", "dbus-only"));
        Assert.Empty(f.Executed);
        Assert.Contains("has no Exec line", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Without_XDG_RUNTIME_DIR_Explains_The_Missing_User_Manager()
    {
        var f = new Fake();
        f.Env.Clear();
        Assert.Equal(1, f.Run("run", "x", "--", "true"));
        Assert.Empty(f.Executed);
        Assert.Contains("XDG_RUNTIME_DIR is not set", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Without_A_Reachable_User_Manager_Is_A_Clear_Error()
    {
        var f = new Fake();
        f.Paths.Clear();
        Assert.Equal(1, f.Run("run", "x", "--", "true"));
        Assert.Empty(f.Executed);
        Assert.Contains("no systemd user manager reachable", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Accepts_The_User_Bus_Instead_Of_The_Private_Socket()
    {
        var f = new Fake();
        f.Paths.Clear();
        f.Paths.Add(Path.Combine("/run/user/1000", "bus"));
        Assert.Equal(0, f.Run("run", "x", "--", "true"));
        Assert.Single(f.Executed);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Without_Systemd_Run_Is_A_Clear_Error()
    {
        var f = new Fake { Missing = true };
        Assert.Equal(1, f.Run("run", "x", "--", "true"));
        Assert.Contains("could not start systemd-run", f.Err.ToString());
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("run")]
    [InlineData("run", "--", "cmd")]
    [InlineData("run", "id", "cmd")]
    public void Run_Usage_Errors_Exit_2_With_The_Usage_Line(params string[] args)
    {
        var f = new Fake();
        Assert.Equal(2, f.Run(args));
        Assert.Empty(f.Executed);
        Assert.Contains("usage: idnet-client-linux run <desktop-id> [-- command args…]", f.Err.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Help_Prints_Usage()
    {
        var f = new Fake();
        Assert.Equal(0, f.Run("run", "--help"));
        Assert.Contains("usage: idnet-client-linux run <desktop-id>", f.Out.ToString());
    }
}
