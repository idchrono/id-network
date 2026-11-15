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

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');
}
