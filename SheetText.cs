using System.Globalization;
using System.Text;

namespace DriveTextSearch;

/// <summary>Collects a worksheet's cells into text, one line per row. Large sheets are handed out in chunks.</summary>
internal sealed class SheetTextBuilder(string location)
{
    private const int ChunkChars = 1_000_000;

    private readonly StringBuilder _main = new();
    // The same rows, with formatted numbers and dates written in other ways. Created only when needed.
    private readonly StringBuilder?[] _variants = new StringBuilder?[CellFormat.VariantCount];

    public void AddCell(string display, string[]? variants = null)
    {
        for (int i = 0; i < _variants.Length; i++)
        {
            string? other = variants?[i];
            if (_variants[i] is null && other is not null && other != display)
                _variants[i] = new StringBuilder().Append(_main);
            _variants[i]?.Append(other ?? display).Append('\t');
        }
        _main.Append(display).Append('\t');
    }

    public void EndRow()
    {
        _main.Append('\n');
        foreach (var v in _variants) v?.Append('\n');
    }

    public bool IsFull => _main.Length >= ChunkChars;

    public TextSegment Take()
    {
        var variants = _variants.Where(v => v is not null).Select(v => v!.ToString()).ToList();
        var segment = new TextSegment(location, _main.ToString(), variants.Count > 0 ? variants : null);
        _main.Clear();
        Array.Clear(_variants);
        return segment;
    }
}

/// <summary>Writes a number the way Excel shows it, plus other ways someone might type it.</summary>
internal static class CellFormat
{
    /// <summary>For dates: 2024-03-05, March 5, 2024, 5 March 2024, short date.
    /// For numbers: unformatted, and without thousands separators.</summary>
    public const int VariantCount = 4;

    private const string ShortDate = "\u0001"; // built-in formats that follow the Windows region settings
    private const string ShortDateTime = "\u0002";

    private static readonly Dictionary<int, string> BuiltIn = new()
    {
        [1] = "0", [2] = "0.00", [3] = "#,##0", [4] = "#,##0.00",
        [5] = "$#,##0;($#,##0)", [6] = "$#,##0;($#,##0)", [7] = "$#,##0.00;($#,##0.00)", [8] = "$#,##0.00;($#,##0.00)",
        [9] = "0%", [10] = "0.00%", [14] = ShortDate, [15] = "d-mmm-yy", [16] = "d-mmm", [17] = "mmm-yy",
        [18] = "h:mm AM/PM", [19] = "h:mm:ss AM/PM", [20] = "h:mm", [21] = "h:mm:ss", [22] = ShortDateTime,
        [37] = "#,##0;(#,##0)", [38] = "#,##0;(#,##0)", [39] = "#,##0.00;(#,##0.00)", [40] = "#,##0.00;(#,##0.00)",
        [41] = "#,##0;(#,##0)", [42] = "$#,##0;($#,##0)", [43] = "#,##0.00;(#,##0.00)", [44] = "$#,##0.00;($#,##0.00)",
        [45] = "mm:ss", [46] = "[h]:mm:ss", [47] = "mm:ss",
    };

    public static string? Code(int formatId, IReadOnlyDictionary<int, string> custom) =>
        custom.TryGetValue(formatId, out var c) ? c : BuiltIn.GetValueOrDefault(formatId);

    public static (string Display, string[]? Variants) Render(double value, string? code, bool date1904, CultureInfo culture)
    {
        string raw = Plain(value, CultureInfo.InvariantCulture);
        string general = Plain(value, culture);
        try
        {
            if (!string.IsNullOrEmpty(code) && !code.Equals("General", StringComparison.OrdinalIgnoreCase))
            {
                if (code is ShortDate or ShortDateTime || IsDate(code))
                {
                    if (ToDate(value, date1904) is { } date)
                        return (RenderDate(date, value, code, culture), DateVariants(date, value, culture));
                }
                else if (RenderNumber(value, code, culture) is { } shown)
                {
                    string ungrouped = shown.Replace(culture.NumberFormat.NumberGroupSeparator, "");
                    return (shown, shown == raw ? null : [raw, ungrouped, ungrouped, ungrouped]);
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            // an unusual format: the plain number will do
        }
        return (general, general == raw ? null : [raw, raw, raw, raw]);
    }

    /// <summary>Like Excel's "General": at most 15 digits, so 0.1+0.2 is 0.3.</summary>
    private static string Plain(double v, CultureInfo culture)
    {
        double abs = Math.Abs(v);
        return abs is 0 or (>= 1e-9 and < 1e20)
            ? ((decimal)v).ToString("0.############################", culture)
            : v.ToString("G15", culture);
    }

    // ------------------------------------------------------------------ dates

    private static bool IsDate(string code)
    {
        foreach (var t in Tokens(FirstSection(code)))
            if (t.Kind == TokenKind.Date) return true;
        return false;
    }

    private static DateTime? ToDate(double v, bool date1904)
    {
        if (double.IsNaN(v) || v < 0 || v > 2958465.99999) return null;
        if (date1904) return new DateTime(1904, 1, 1).AddSeconds(Math.Round(v * 86400));
        // Excel believes 29 February 1900 existed, so days before it are one off.
        return new DateTime(1899, 12, 30).AddDays(v >= 1 && v < 60 ? 1 : 0).AddSeconds(Math.Round(v * 86400));
    }

    private static string[] DateVariants(DateTime d, double v, CultureInfo culture)
    {
        string time = d.TimeOfDay == TimeSpan.Zero ? "" : " " + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (v < 1)
        {
            string t12 = d.ToString("h:mm tt", CultureInfo.InvariantCulture);
            return [d.ToString("HH:mm", CultureInfo.InvariantCulture), t12, t12, t12];
        }
        return
        [
            d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + time,
            d.ToString("MMMM d, yyyy", culture) + time,
            d.ToString("d MMMM yyyy", culture) + time,
            d.ToString("d", culture) + time,
        ];
    }

    private static string RenderDate(DateTime d, double value, string code, CultureInfo culture)
    {
        if (code == ShortDate) return d.ToString("d", culture);
        if (code == ShortDateTime) return d.ToString("d", culture) + " " + d.ToString("H:mm", CultureInfo.InvariantCulture);

        var tokens = Tokens(FirstSection(code));
        bool twelveHour = tokens.Any(t => t.Kind == TokenKind.Date && t.Text.Contains('/'));
        var sb = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            var (kind, text) = tokens[i];
            if (kind == TokenKind.Literal) { sb.Append(text); continue; }
            if (kind != TokenKind.Date) continue;

            int len = text.Length;
            char c = char.ToLowerInvariant(text[0]);
            if (text.Contains('/')) { sb.Append(d.Hour < 12 ? "AM" : "PM"); continue; }
            if (c == '[') { sb.Append(((long)Math.Floor(value * 24 + 1e-9)).ToString(CultureInfo.InvariantCulture)); continue; }

            // "m" is minutes right after hours or right before seconds, otherwise months.
            if (c == 'm' && len <= 2 && (NeighbourUnit(tokens, i, -1) is 'h' or '[' || NeighbourUnit(tokens, i, 1) == 's'))
            {
                sb.Append(d.Minute.ToString(len == 1 ? "0" : "00", CultureInfo.InvariantCulture));
                continue;
            }
            int hour = twelveHour ? (d.Hour + 11) % 12 + 1 : d.Hour;
            sb.Append(c switch
            {
                'd' => len switch { 1 => d.Day.ToString("0"), 2 => d.Day.ToString("00"), 3 => d.ToString("ddd", culture), _ => d.ToString("dddd", culture) },
                'm' => len switch
                {
                    1 => d.Month.ToString("0"), 2 => d.Month.ToString("00"), 3 => d.ToString("MMM", culture),
                    5 => d.ToString("MMMM", culture)[..1], _ => d.ToString("MMMM", culture),
                },
                'y' => len <= 2 ? (d.Year % 100).ToString("00") : d.Year.ToString("0000"),
                'h' => hour.ToString(len == 1 ? "0" : "00"),
                _ => d.Second.ToString(len == 1 ? "0" : "00"),
            });
        }
        return sb.ToString().Trim();
    }

    private static char NeighbourUnit(List<(TokenKind Kind, string Text)> tokens, int i, int step)
    {
        for (i += step; i >= 0 && i < tokens.Count; i += step)
            if (tokens[i].Kind == TokenKind.Date) return char.ToLowerInvariant(tokens[i].Text[0]);
        return '\0';
    }

    // ------------------------------------------------------------------ numbers

    private static string? RenderNumber(double value, string code, CultureInfo culture)
    {
        var sections = Sections(code);
        bool ownNegative = value < 0 && sections.Count > 1;
        string section = ownNegative ? sections[1] : value == 0 && sections.Count > 2 ? sections[2] : sections[0];
        if (section.Contains("General", StringComparison.OrdinalIgnoreCase)) return null;
        var tokens = Tokens(section);
        if (tokens.Any(t => t.Kind == TokenKind.Unsupported)) return null;

        string all = string.Concat(tokens.Where(t => t.Kind == TokenKind.Digits).Select(t => t.Text));
        string sign = value < 0 && !ownNegative ? culture.NumberFormat.NegativeSign : "";
        double abs = Math.Abs(value);
        if (abs >= 1e15) return null;
        var sb = new StringBuilder(sign);

        if (all.Length > 0 && !all.Contains('.') && !all.Contains(','))
        {
            // Whole number, possibly split up like 000-00-0000: fill the places from the right.
            string digits = ((decimal)Math.Round(abs, MidpointRounding.AwayFromZero)).ToString("0", CultureInfo.InvariantCulture);
            if (tokens.Any(t => t is { Kind: TokenKind.Literal, Text: "%" }))
                digits = ((decimal)Math.Round(abs * 100, MidpointRounding.AwayFromZero)).ToString("0", CultureInfo.InvariantCulture);
            if (digits == "0") digits = "";
            digits = digits.PadLeft(all.Length, ' ');
            int extra = digits.Length - all.Length, at = 0;
            foreach (var (kind, text) in tokens)
            {
                if (kind == TokenKind.Literal) { sb.Append(text); continue; }
                if (at == 0 && extra > 0) sb.Append(digits, 0, extra);
                foreach (char place in text)
                {
                    char d = digits[extra + at++];
                    if (d != ' ') sb.Append(d);
                    else if (place == '0') sb.Append('0');
                }
            }
            return sb.ToString().Trim();
        }

        if (all.EndsWith(',')) return null; // "in thousands" formats
        if (tokens.Any(t => t is { Kind: TokenKind.Literal, Text: "%" })) abs *= 100;
        int dot = all.IndexOf('.');
        int decimals = dot < 0 ? 0 : all.Length - dot - 1;
        int required = dot < 0 ? 0 : all[(dot + 1)..].Count(c => c == '0');
        string whole = all.Contains(',') ? "#,##0" : "0";
        string net = whole + (decimals > 0 ? "." + new string('0', required) + new string('#', decimals - required) : "");
        string number = Math.Round((decimal)abs, Math.Min(decimals, 28), MidpointRounding.AwayFromZero).ToString(net, culture);

        bool done = false;
        foreach (var (kind, text) in tokens)
        {
            if (kind == TokenKind.Literal) sb.Append(text);
            else if (!done) { sb.Append(number); done = true; }
        }
        return sb.ToString().Trim();
    }

    // ------------------------------------------------------------------ format codes

    private enum TokenKind { Literal, Digits, Date, Unsupported }

    private static string FirstSection(string code) => Sections(code)[0];

    private static List<string> Sections(string code)
    {
        var result = new List<string>();
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < code.Length; i++)
        {
            if (code[i] == '"') quoted = !quoted;
            else if (code[i] == '\\' && !quoted) i++;
            else if (code[i] == ';' && !quoted)
            {
                result.Add(code[start..i]);
                start = i + 1;
            }
        }
        result.Add(code[start..]);
        return result;
    }

    private static List<(TokenKind Kind, string Text)> Tokens(string f)
    {
        var result = new List<(TokenKind, string)>();
        int i = 0;
        while (i < f.Length)
        {
            char c = f[i];
            int start = i;
            switch (c)
            {
                case '"':
                    int q = f.IndexOf('"', i + 1);
                    if (q < 0) q = f.Length;
                    result.Add((TokenKind.Literal, f[(i + 1)..q]));
                    i = q + 1;
                    continue;
                case '\\':
                    if (i + 1 < f.Length) result.Add((TokenKind.Literal, f[i + 1].ToString()));
                    i += 2;
                    continue;
                case '_': // a gap as wide as the next character
                    result.Add((TokenKind.Literal, " "));
                    i += 2;
                    continue;
                case '*': // fill with the next character
                    i += 2;
                    continue;
                case '[':
                    int end = f.IndexOf(']', i);
                    if (end < 0) end = f.Length - 1;
                    string inner = f[(i + 1)..end];
                    if (inner.StartsWith('$')) // [$€-407]: currency symbol and language
                    {
                        int dash = inner.IndexOf('-');
                        result.Add((TokenKind.Literal, dash < 0 ? inner[1..] : inner[1..dash]));
                    }
                    else if (inner.Length > 0 && inner.All(x => x is 'h' or 'H'))
                    {
                        result.Add((TokenKind.Date, "[h]"));
                    }
                    else if (inner.Length > 0 && inner.All(x => x is 'm' or 'M' or 's' or 'S'))
                    {
                        result.Add((TokenKind.Unsupported, inner));
                    }
                    i = end + 1;
                    continue;
                case '0' or '#' or '?' or '.' or ',':
                    while (i < f.Length && f[i] is '0' or '#' or '?' or '.' or ',') i++;
                    string run = f[start..i];
                    bool places = run.Any(x => x is '0' or '#' or '?');
                    result.Add((places ? TokenKind.Digits : TokenKind.Literal, run));
                    continue;
                case '@':
                    result.Add((TokenKind.Unsupported, "@"));
                    i++;
                    continue;
            }

            if (string.Compare(f, i, "AM/PM", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) { result.Add((TokenKind.Date, "AM/PM")); i += 5; continue; }
            if (string.Compare(f, i, "A/P", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) { result.Add((TokenKind.Date, "A/P")); i += 3; continue; }
            char lower = char.ToLowerInvariant(c);
            if (lower == 'e') { result.Add((TokenKind.Unsupported, "E")); i++; continue; }
            if (lower is 'd' or 'm' or 'y' or 'h' or 's')
            {
                while (i < f.Length && char.ToLowerInvariant(f[i]) == lower) i++;
                result.Add((TokenKind.Date, f[start..i]));
                continue;
            }
            // "# ?/?" is a fraction; elsewhere "/" is just a separator.
            if (c == '/' && result.Count > 0 && result[^1].Item1 == TokenKind.Digits) result.Add((TokenKind.Unsupported, "/"));
            else result.Add((TokenKind.Literal, c.ToString()));
            i++;
        }
        return result;
    }
}
