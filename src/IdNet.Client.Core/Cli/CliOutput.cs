namespace IdNet.Client.Cli;

/// <summary>The CLI's list-command output: a fixed-width column table.</summary>
internal static class CliOutput
{
    public static void PrintTable(string[] headers, string[][] rows)
    {
        var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Max(r => r[i].Length))).ToArray();
        Console.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))));
        foreach (var row in rows)
        {
            Console.WriteLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
        }
    }

    /// <summary>The same fixed-width table with optional per-row note lines printed directly under their row, indented
    /// past the first column (plan diagnostics-doctor-page: the doctor command's fail hints). Additive overload — the
    /// original two-arg method above is untouched for its existing callers.</summary>
    public static void PrintTable(string[] headers, string[][] rows, IReadOnlyList<string?> notes)
    {
        var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Max(r => r[i].Length))).ToArray();
        Console.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))));
        for (var i = 0; i < rows.Length; i++)
        {
            Console.WriteLine(string.Join("  ", rows[i].Select((c, j) => c.PadRight(widths[j]))).TrimEnd());
            if (i < notes.Count && notes[i] is { Length: > 0 } note)
            {
                Console.WriteLine($"{new string(' ', widths[0] + 2)}hint: {note}");
            }
        }
    }
}
