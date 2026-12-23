using System.Text;

namespace ClickZen.Core.Automation;

/// <summary>
/// Minimal RFC 4180 CSV reader (quoted fields, escaped quotes, embedded newlines, CRLF/LF/CR, UTF-8 BOM).
/// Used by <see cref="CsvReadAction"/> to read account lists and other tabular data on the host machine.
/// </summary>
public static class CsvTable
{
    public static IReadOnlyList<IReadOnlyList<string>> Load(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    public static List<List<string>> Parse(string? text)
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrEmpty(text))
        {
            return rows;
        }

        var i = 0;
        if (text[0] == '\uFEFF')
        {
            i++;
        }

        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var hadQuote = false;

        while (i < text.Length)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i += 2;
                        continue;
                    }

                    quoted = false;
                    i++;
                    continue;
                }

                cell.Append(c);
                i++;
                continue;
            }

            if (c == '"' && cell.Length == 0)
            {
                quoted = true;
                hadQuote = true;
                i++;
                continue;
            }

            if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
                hadQuote = false;
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                hadQuote = false;
                if (IsNonEmpty(row))
                {
                    rows.Add(row);
                }

                row = [];
                i += c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                continue;
            }

            cell.Append(c);
            i++;
        }

        if (cell.Length > 0 || row.Count > 0 || hadQuote)
        {
            row.Add(cell.ToString());
            if (IsNonEmpty(row))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private static bool IsNonEmpty(List<string> row) => row.Count > 1 || row[0].Length > 0;
}
