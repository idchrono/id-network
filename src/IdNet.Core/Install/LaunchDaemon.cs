using System.Text;

namespace IdNet.Core.Install;

/// <summary>Renders a <see cref="ServiceDescriptor"/> into the macOS LaunchDaemon plist the deleted
/// the retired shell installer wrote — now produced by the binary itself (spec #215).</summary>
/// <remarks>Pure text, pinned by a golden test. Deliberately carries NO admin token: #211 closed the old installer's
/// "token in a 0644 plist and in <c>ps</c>" leak, so the daemon's web token comes from its own 0600 file / console log
/// instead. All values are XML-escaped (a join URL may legally contain <c>&amp;</c> or <c>&lt;</c>).</remarks>
public static class LaunchDaemon
{
    /// <summary>The plist directory macOS launchd reads for system-wide daemons.</summary>
    public const string Directory = "/Library/LaunchDaemons";

    /// <summary>The plist path for a label.</summary>
    public static string PlistPath(string label) => Path.Combine(Directory, label + ".plist");

    /// <summary>Renders the plist text, newline-terminated, with the installer's original key order and 4-space indentation.</summary>
    public static string RenderPlist(ServiceDescriptor d)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        sb.Append("<dict>\n");
        sb.Append("    <key>Label</key>\n");
        sb.Append("    <string>").Append(Escape(d.Name)).Append("</string>\n");
        sb.Append("    <key>ProgramArguments</key>\n");
        sb.Append("    <array>\n");
        sb.Append("        <string>").Append(Escape(d.ExecPath)).Append("</string>\n");
        foreach (var arg in d.ExecArgs)
        {
            sb.Append("        <string>").Append(Escape(arg)).Append("</string>\n");
        }

        sb.Append("    </array>\n");
        if (d.RunAtLoad)
        {
            sb.Append("    <key>RunAtLoad</key>\n    <true/>\n");
        }

        if (d.KeepAlive)
        {
            sb.Append("    <key>KeepAlive</key>\n    <true/>\n");
        }

        sb.Append("    <key>ProcessType</key>\n    <string>Background</string>\n");
        if (d.ExitTimeOut is { } exitTimeout)
        {
            sb.Append("    <key>ExitTimeOut</key>\n    <integer>").Append(exitTimeout).Append("</integer>\n");
        }

        if (d.StandardOutPath is { Length: > 0 } stdout)
        {
            sb.Append("    <key>StandardOutPath</key>\n    <string>").Append(Escape(stdout)).Append("</string>\n");
        }

        if (d.StandardErrorPath is { Length: > 0 } stderr)
        {
            sb.Append("    <key>StandardErrorPath</key>\n    <string>").Append(Escape(stderr)).Append("</string>\n");
        }

        sb.Append("</dict>\n");
        sb.Append("</plist>\n");
        return sb.ToString();
    }

    /// <summary>XML text escaping (<c>&amp; &lt; &gt; " '</c>) — the only characters that can break a plist string.</summary>
    public static string Escape(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("'", "&apos;", StringComparison.Ordinal);
}
