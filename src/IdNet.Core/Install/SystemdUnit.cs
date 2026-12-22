using System.IO;
using System.Text;

namespace IdNet.Core.Install;

/// <summary>Renders a <see cref="ServiceDescriptor"/> into a systemd unit — the layout the deleted
/// the retired shell installer wrote for both roles, now produced by the binaries themselves (spec #215).</summary>
/// <remarks>Pure text, no disk and no process: the installer writes the result to <c>/etc/systemd/system/&lt;name&gt;.service</c>
/// and the unit test pins the exact bytes, so a silently dropped hardening line fails CI instead of a deployed host.
/// Argument quoting follows systemd's unit-file rules (whitespace and quotes force double quotes, <c>%</c> is escaped
/// as <c>%%</c>) — a join URL with <c>&amp;</c> or <c>%</c> must survive intact.</remarks>
public static class SystemdUnit
{
    /// <summary>Renders the full unit text, newline-terminated, with a fixed section and directive order.</summary>
    public static string Render(ServiceDescriptor d)
    {
        var sb = new StringBuilder();
        sb.Append("[Unit]\n");
        sb.Append("Description=").Append(OneLine(d.Description)).Append('\n');
        if (d.Wants.Count > 0)
        {
            sb.Append("Wants=").AppendJoin(' ', d.Wants).Append('\n');
        }

        if (d.After.Count > 0)
        {
            sb.Append("After=").AppendJoin(' ', d.After).Append('\n');
        }

        sb.Append("\n[Service]\n");
        sb.Append("Type=simple\n");
        sb.Append("ExecStart=").Append(ExecLine(d)).Append('\n');
        sb.Append("Restart=").Append(d.Restart).Append('\n');
        sb.Append("RestartSec=").Append(d.RestartSec).Append('\n');
        sb.Append("User=").Append(d.User).Append('\n');
        sb.Append("Group=").Append(d.Group).Append('\n');

        // Hardening block, fixed order (a golden test pins it). The desktop client needs none of the server's
        // isolation — it edits the host's routes and creates a TUN device, exactly like the old unit did.
        if (d.NoNewPrivileges)
        {
            sb.Append("NoNewPrivileges=true\n");
        }

        if (d.ProtectSystemFull)
        {
            sb.Append("ProtectSystem=full\n");
        }

        if (d.ProtectHome)
        {
            sb.Append("ProtectHome=true\n");
        }

        if (d.ReadWritePaths is { Length: > 0 } writable)
        {
            sb.Append("ReadWritePaths=").Append(writable).Append('\n');
        }

        if (d.AmbientCapabilities is { Length: > 0 } caps)
        {
            sb.Append("AmbientCapabilities=").Append(caps).Append('\n');
        }

        if (d.CapabilityBoundingSet is { Length: > 0 } bounding)
        {
            sb.Append("CapabilityBoundingSet=").Append(bounding).Append('\n');
        }

        if (d.DeviceAllow is { Length: > 0 } allow)
        {
            sb.Append("DeviceAllow=").Append(allow).Append('\n');
        }

        if (d.KillSignal is { Length: > 0 } signal)
        {
            sb.Append("KillSignal=").Append(signal).Append('\n');
        }

        if (d.TimeoutStopSec is { } timeout)
        {
            sb.Append("TimeoutStopSec=").Append(timeout).Append('\n');
        }

        foreach (var env in d.Environment)
        {
            sb.Append("Environment=").Append(OneLine(env)).Append('\n');
        }

        if (d.EnvironmentFile is { Length: > 0 } envFile)
        {
            // "-" = optional: the client/server generate their own token when the file is absent, and a unit must
            // never fail to start because an optional secret file is missing (the old installers wrote exactly this).
            sb.Append("EnvironmentFile=-").Append(envFile).Append('\n');
        }

        if (d.ExecStopPost is { Length: > 0 } stopPost)
        {
            sb.Append("ExecStopPost=").Append(stopPost).Append('\n');
        }

        sb.Append("\n[Install]\n");
        sb.Append("WantedBy=multi-user.target\n");
        return sb.ToString();
    }

    /// <summary>The unit file path systemd reads for this descriptor's name.</summary>
    public static string UnitPath(ServiceDescriptor d) => UnitPath(d.Name);

    /// <summary>The unit file path for a unit name (the installers' default <c>/etc/systemd/system</c>).</summary>
    public static string UnitPath(string name) => $"/etc/systemd/system/{name}.service";

    /// <summary>Quotes one systemd argument: only whitespace/quotes force quoting, and <c>%</c> is always doubled
    /// (systemd expands <c>%</c> specifiers even inside quotes).</summary>
    public static string QuoteArgument(string arg)
    {
        var escaped = arg.Replace("%", "%%", StringComparison.Ordinal);
        if (escaped.Length == 0 || escaped.IndexOfAny([' ', '\t', '"', '\'']) >= 0)
        {
            return "\"" + escaped.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        }

        return escaped;
    }

    private static string ExecLine(ServiceDescriptor d)
    {
        var sb = new StringBuilder(QuoteArgument(d.ExecPath));
        foreach (var arg in d.ExecArgs)
        {
            sb.Append(' ').Append(QuoteArgument(arg));
        }

        return sb.ToString();
    }

    /// <summary>#319: migrate the legacy client stop hook. When an <c>ExecStopPost=</c> line of the unit is exactly this
    /// binary (<paramref name="self"/>, full-path-compared after unquoting) plus the single <c>cleanup-routing</c>
    /// argument — the pre-#319 shape that lifted the leak guard on every stop — those lines become the quoted,
    /// flag-carrying command every other line byte-identical. Null when nothing rewrites: no such line, another binary,
    /// extra or hand-edited arguments, or the flag already present — hand-edited and foreign units are never touched
    /// (#319's stated risk).</summary>
    public static string? MigrateExecStopPost(string unitText, string self)
    {
        var lines = unitText.Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("ExecStopPost=", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = SplitExecTokens(lines[i]["ExecStopPost=".Length..]);
            if (tokens.Count != 2 || tokens[1] != "cleanup-routing"
                || !string.Equals(Path.GetFullPath(UnquoteExecToken(tokens[0])), self, StringComparison.Ordinal))
            {
                continue;
            }

            lines[i] = "ExecStopPost=" + QuoteArgument(self) + " cleanup-routing --keep-leak-guard";
            changed = true;
        }

        return changed ? string.Join('\n', lines) : null;
    }

    /// <summary>Splits a rendered <c>Exec…=</c> value back into its rendered tokens: single-space separated, where
    /// a <c>"…"</c> run may carry spaces and the renderer's <c>\x</c> escapes keep a quote from ending it. Tokens are
    /// kept verbatim — no unescaping, no requoting.</summary>
    public static List<string> SplitExecTokens(string value)
    {
        var tokens = new List<string>();
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= value.Length; i++)
        {
            var c = i < value.Length ? value[i] : ' ';
            if (quoted)
            {
                if (c == '\\')
                {
                    i++; // an escaped char is never a delimiter or a quote
                }
                else if (c == '"')
                {
                    quoted = false;
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ' ')
            {
                if (i > start)
                {
                    tokens.Add(value[start..i]);
                }

                start = i + 1;
            }
        }

        return tokens;
    }

    /// <summary>The inverse of <see cref="QuoteArgument"/> for one token: a <c>"…"</c> run loses its quotes
    /// and backslash escapes, and every <c>%%</c> collapses back to a single <c>%</c>.</summary>
    public static string UnquoteExecToken(string token)
    {
        var quoted = token.Length >= 2 && token[0] == '"' && token[^1] == '"';
        var from = quoted ? 1 : 0;
        var to = quoted ? token.Length - 1 : token.Length;
        var chars = new char[token.Length];
        var length = 0;
        for (var i = from; i < to; i++)
        {
            var c = token[i];
            if (quoted && c == '\\' && i + 1 < to)
            {
                chars[length++] = token[++i]; // \" and \\ — an escape never ends the quote (cf. SplitExecTokens)
            }
            else if (c == '%' && i + 1 < to && token[i + 1] == '%')
            {
                chars[length++] = '%';
                i++;
            }
            else
            {
                chars[length++] = c;
            }
        }

        return new string(chars, 0, length);
    }

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');
}
