using System.Text;

namespace Sockless.Nexus.Common;

/// <summary>Reads and writes CSV as spreadsheets do (RFC 4180). Reads semicolons too, which Excel uses in many countries.</summary>
public static class Csv
{
    public static List<string[]> Read(string text)
    {
        text = text.TrimStart('\uFEFF');
        var firstLine = text.AsSpan(0, text.IndexOf('\n') is var end and >= 0 ? end : text.Length);
        var separator = firstLine.Count(';') > firstLine.Count(',') ? ';' : ',';
        List<string[]> rows = [];
        List<string> row = [];
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                    field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"')
                    field.Append(text[++i]);
                else
                    quoted = false;
            }
            else if (c == '"' && field.Length == 0)
                quoted = true;
            else if (c == separator)
                EndField();
            else if (c == '\n')
                EndRow();
            else if (c != '\r')
                field.Append(c);
        }
        EndRow();
        return rows;

        void EndField()
        {
            var value = field.ToString().Trim();
            row.Add(value is ['\'', '=' or '+' or '-' or '@', ..] ? value[1..] : value);
            field.Clear();
        }

        void EndRow()
        {
            EndField();
            if (row.Any(f => f != ""))
                rows.Add([.. row]);
            row.Clear();
        }
    }

    /// <summary>A spreadsheet runs text that starts like a formula, and names can come from strangers' devices. An apostrophe stops that.</summary>
    public static string Write(IEnumerable<IEnumerable<string?>> rows) => string.Concat(rows.Select(row => string.Join(',', row.Select(Field)) + "\r\n"));

    private static string Field(string? value)
    {
        value ??= "";
        if (value is ['=' or '+' or '-' or '@' or '\t', ..])
            value = "'" + value;
        return value.AsSpan().ContainsAny(",;\"\r\n") ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
