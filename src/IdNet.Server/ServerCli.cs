namespace IdNet.Server;

/// <summary>Pure server CLI parsing helpers extracted from <c>Program.cs</c> so their behavior can be pinned
/// without starting a host or binding a port.</summary>
internal static class ServerCli
{
    /// <summary>The server's default embedded web-UI port.</summary>
    internal const int DefaultWebPort = 8787;

    /// <summary>Optional port flag: absent = null; bare <c>--web-port</c> (or a non-numeric/out-of-range value) =
    /// <see cref="DefaultWebPort"/>; an explicit <c>0..65535</c> = that value.</summary>
    internal static int? WebPort(string[] args, string flag = "--web-port")
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == flag)
            {
                return i + 1 < args.Length && int.TryParse(args[i + 1], out var p) && p is >= 0 and <= 65535 ? p : DefaultWebPort;
            }
        }

        return null;
    }
}
