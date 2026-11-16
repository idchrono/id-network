using System.Text;

namespace IdNet.Client.Cli;

/// <summary>Builds a client binary's <c>-h/--help</c> command table (plan manage-running-client): one row per
/// command <see cref="App.ClientHost"/> dispatches, living beside the one-shot commands it documents so help and
/// dispatch cannot drift — the hand-maintained per-binary Usage consts were how <c>port-forwards</c> went missing
/// and <c>apps|domains</c> route modes outlived their removal. Per-binary: the invocation name every command row
/// starts with is passed in, the Linux-only <c>run</c> helper is toggled per platform, and the tagline says what
/// the name is introducing. macOS/Windows keep their hand-written text until they adopt this.</summary>
public static class CliUsage
{
    /// <summary>The column every command description starts at; a command that reaches it keeps a single space before its own.</summary>
    private const int DescColumn = 52;

    /// <summary>The usage text: header, the command rows (the <c>run</c> row only when the platform dispatches it),
    /// the Options block and the privileges footer — exactly what <c>-h</c>/<c>--help</c> print.</summary>
    public static string For(string binary, string tagline, bool includeRun)
    {
        var text = new StringBuilder();
        var nl = Environment.NewLine;
        text.Append($"{binary} — {tagline}").Append(nl).Append(nl);
        foreach (var (sub, cmd, desc) in Commands)
        {
            AppendRow(text, nl, binary, sub, cmd, desc);
        }
        if (includeRun)
        {
            AppendRow(text, nl, binary, false, "run <desktop-id> [-- cmd args]",
            [
                "start an app (its .desktop Exec, or the given command) in its own systemd user scope so",
                "per-app tunnel selection catches it — for apps started from a terminal; run as your",
                "desktop user (no root, no sudo)",
            ]);
        }
        text.Append(nl).Append(Options).Append(nl).Append(nl).Append(Footer);
        return text.ToString();
    }

    // The command rows of the table, in dispatch order: (sub-verb row?, command, description — continuation lines
    // align under DescColumn). One entry per command ClientHost (or the platform's Program.cs) dispatches.
    private static readonly (bool Sub, string Cmd, string[] Desc)[] Commands =
    [
        (false, "", ["start: profiles + web UI; connect from the browser"]),
        (false, "--config FILE|URL",
        [
            "import the web-UI one-time join link (URL) or config (FILE) and connect",
            "immediately — service mode (headless-safe; nothing else to configure)",
        ]),
        (false, "idnet://join?url=…",
        [
            "URL-scheme form (the join page's \"Open in idnet app\" button) — same as",
            "--config <url>; if an instance is already running the import is handed to it",
            "over ~/.config/idnet/ctl.sock and this process exits",
        ]),
        (false, "status",
        [
            "echo the running instance's state — session, profile, overlay IP,",
            "gateway, web UI URL — a pure state echo; doctor is the active checklist suite.",
            "exits 1 when no instance is running (start the client first)",
        ]),
        (false, "connect [profile-name]", ["ask the running instance to connect now, with that profile when given"]),
        (false, "disconnect", ["stop the running instance's mesh session — the app and its web UI keep running"]),
        (false, "install-service …",
        [
            "install this client as a system service (systemd unit / LaunchDaemon / Windows service)",
            "or update the installed one in place — --join, --web, --exit-node, --auto-update, --dry-run",
        ]),
        (false, "uninstall-service …",
        [
            "remove the service and binary; --purge-data also deletes this client's state",
        ]),
        (false, "cleanup-routing",
        [
            "remove full-tunnel / proxy-mode ip rules and the DNS-redirection iptables",
            "chain left behind (crash recovery)",
        ]),
        (false, "peers [--web-port N] [--web-token T]",
        [
            "list connected mesh peers with overlay IP + DNS name, from the running",
            "instance's web ui (default port 8788). Token: --web-token, $IDNET_WEB_TOKEN",
            "or the token file <config dir>/web-token",
        ]),
        (false, "doctor [--json]",
        [
            "run the layered ACTIVE connectivity checklist suite against the running",
            "instance's web ui (port/token as for peers) — active checks; status only",
            "echoes state. Prints a LAYER/CHECK/STATUS/DETAIL table with hints under",
            "failures; exit 0 = no failing check, 1 = any fail or unreachable;",
            "--json prints the raw report body",
        ]),
        (false, "doctor report [file]",
        [
            "download the one-file AI-ready diagnostic report (Markdown: state, dns",
            "counters incl. receiveErrors, last doctor run, platform probes, warn/error",
            "log tail) to stdout or FILE — hand it to a human or an AI agent as-is",
        ]),
        (false, "access-rules …", ["manage per-peer allow/block rules (~/.config/idnet/access-rules.json):"]),
        (true, "list", ["show the current rules"]),
        (true, "add <nodeId|*> allow|block [--ports 22,80-90]",
        [
            "\"*\" covers every peer — exact-node rules outrank it; e.g. --ports 22,80-90",
            "(default: all ports); a running instance hot-reloads this file automatically",
        ]),
        (true, "remove <ruleId|nodeId>", ["drop one rule by id — or every rule for that node"]),
        (false, "exit-rules …", ["manage per-domain exit-node routing (~/.config/idnet/routing.json):"]),
        (true, "list",
        [
            "show the domain rules switch, the default and the rules (each names its",
            "gateway — the static per-exit-node section it belongs to); a running",
            "instance hot-reloads this file automatically",
        ]),
        (true, "on|off",
        [
            "switch the domain rules on/off (off keeps every rule, not applied); a",
            "running client in full tunnel applies it live — enable|disable are aliases",
        ]),
        (true, "add <nodeId> --pattern '…' [--before ruleId]",
        [
            "route matching domains through that gateway (first match wins); the",
            "nodeId IS the static section the rule joins — no groups to create",
        ]),
        (true, "remove <ruleId|pattern>", ["drop one rule by id — or every rule with that pattern"]),
        (true, "default set <nodeId>|clear", ["fallback exit-node for unmatched traffic (cleared = auto-pick as before)"]),
        (true, "observe on|off",
        [
            "capture mode: run DNS observation even with ZERO rules, so a fresh device can",
            "start capturing; nothing is routed by it until you add rules (list cleared each connect)",
        ]),
        (true, "add-from-capture <nodeId> [--all|--domain a,b]",
        [
            "one rule per captured domain — pattern matches that domain + its subdomains",
            "only; idempotent re-runs; every rule joins the section of the given nodeId",
        ]),
        (false, "internet-filter …", ["manage the internet filter (~/.config/idnet/routing.json):"]),
        (true, "list",
        [
            "show the mode and the domain/CIDR lists (with a note when domain rules",
            "are inert on this machine); a running instance hot-reloads this file",
        ]),
        (true, "mode all|whitelist|blacklist|off", ["set the methodology (off clears the lists)"]),
        (true, "add <entry>", ["one entry — a.b.c.d/prefix joins the CIDR list, anything else is a domain regex"]),
        (true, "remove <entry>", ["drop one entry by its exact text from whichever list holds it"]),
        (false, "port-forwards …",
        [
            "manage port forwards (~/.config/idnet/port-forwards.json) — a running",
            "instance hot-reloads this file and reconciles the listeners without reconnect:",
        ]),
        (true, "list", ["show the current forwards: id, listen port, target"]),
        (true, "add <listenPort> <targetIp> <targetPort>", ["forward a local TCP port to a target host/port"]),
        (true, "update <id> [--listen N] [--ip X] [--port N]", ["change one or more fields of an existing forward"]),
        (true, "remove <id|listenPort>", ["drop one forward by id — or by its listen port"]),
    ];

    /// <summary>One row: the command (binary-prefixed at the top level, indented for sub-verbs) with its first
    /// description line padded to <see cref="DescColumn"/> — or one space past a command that already reached it —
    /// and continuation lines aligned under it.</summary>
    private static void AppendRow(StringBuilder text, string nl, string binary, bool sub, string cmd, string[] desc)
    {
        var head = sub ? "      " + cmd : cmd.Length > 0 ? $"  {binary} {cmd}" : $"  {binary}";
        text.Append(head);
        if (desc.Length > 0)
        {
            text.Append(head.Length >= DescColumn - 1 ? " " : new string(' ', DescColumn - head.Length));
            text.Append(desc[0]);
        }
        text.Append(nl);
        for (var i = 1; i < desc.Length; i++)
        {
            text.Append(new string(' ', DescColumn)).Append(desc[i]).Append(nl);
        }
    }

    private const string Options = """
        Options:
          --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                             FILE (offline / old-server fallback); a bare argument works too. The link is
                             single-use: this fetch burns it on the server.
          --allow-insecure-config-url
                             let --config fetch a plain http:// join link from a PUBLIC address (default: refused —
                             the config carries the device's key and must not cross a public network unencrypted;
                             use an https:// url or a LAN/mesh-overlay address). Env
                             IDNET_ALLOW_INSECURE_CONFIG_URL applies when the flag is absent.
          --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
          --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
          --web-token TOKEN  UI token — env IDNET_WEB_TOKEN applies when the flag is absent, then the token
                             file <config dir>/web-token (default: a token generated at first start and saved there)
          --exit-node        with --config: run this device as an EXIT NODE — it advertises internet exit to the
                             network and enables forwarding + MASQUERADE for the overlay range, so other devices'
                             traffic can leave the mesh through it (the network's routing rules in the server UI
                             pick who uses it; with no policy it becomes the default exit). Needs root/CAP_NET_ADMIN.
          --auto-update ON|OFF  unattended self-updates: apply newer announced versions without asking (default OFF).
                                Overrides ~/.config/idnet/update-settings.json; env IDNET_AUTO_UPDATE sits between them.
          --transport UDP|TCP  data-plane transport for this run: tcp carries all mesh traffic over one TCP link to the
                               server (relay-only; for networks where UDP is lossy/blocked). Overrides ~/.config/idnet/routing.json (default udp).
          --log-level LEVEL  minimum level kept in the log files + web ui log: debug|info|warn|error (default debug);
                             env IDNET_LOG_LEVEL applies when the flag is absent. The stderr mirror always shows info and above.
          -v, --version      print the version and exit
          -h, --help         show this help
        """;

    private const string Footer = """
        Needs root or CAP_NET_ADMIN (TUN + routing): run with sudo, or `setcap cap_net_admin+ep` the binary.
        """;
}
