using System.Text;

namespace EpisodeAlert.Domain.Services;

/// <summary>
/// RFC 4180 CSV encoder with spreadsheet formula-injection neutralization.
/// </summary>
public static class CsvExportFormatter
{
    public const string CrLf = "\r\n";

    public static string FormatRow(params string?[] fields)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(EscapeField(fields[i]));
        }
        return sb.ToString();
    }

    public static string EscapeField(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var value = NeutralizeFormula(raw);
        var needsQuoting = false;
        foreach (var ch in value)
        {
            if (ch is ',' or '"' or '\r' or '\n')
            {
                needsQuoting = true;
                break;
            }
        }

        if (!needsQuoting)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (var ch in value)
        {
            if (ch == '"') sb.Append("\"\"");
            else sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Prefixes cells beginning with spreadsheet formula triggers (=, +, -, @, tab, CR, LF),
    /// including when preceded by leading whitespace or newlines, with a single quote.
    /// </summary>
    private static string NeutralizeFormula(string value)
    {
        if (value.Length == 0) return value;
        var first = value[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
        {
            return "'" + value;
        }
        var trimmed = value.TrimStart(' ', '\t', '\r', '\n');
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@')
        {
            return "'" + value;
        }
        return value;
    }
}
