using System.Globalization;

namespace TaiNgheVN.Core.Utilities;

/// <summary>CSV escaping an toàn: tránh formula injection (=,+,-,@) và escape dấu nháy.</summary>
public static class CsvFormat
{
    public static string Escape(object? value)
    {
        var s = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (s.Length > 0)
        {
            var first = s[0];
            if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
                s = "'" + s;
        }
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
