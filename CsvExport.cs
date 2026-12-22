using System.Globalization;
using System.Text;

namespace DriveTextSearch;

/// <summary>Writes search results as a CSV file that opens directly in Excel.</summary>
internal static class CsvExport
{
    public static void Write(string path, IEnumerable<SearchHit> hits, IEnumerable<SearchProblem> problems, CultureInfo culture)
    {
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Write(writer, hits, problems, culture);
    }

    public static void Write(TextWriter writer, IEnumerable<SearchHit> hits, IEnumerable<SearchProblem> problems, CultureInfo culture)
    {
        // Excel splits columns at the Windows list separator, which is ";" in much of Europe and Quebec.
        string separator = culture.TextInfo.ListSeparator == ";" ? ";" : ",";
        void Row(params string[] cells) => writer.Write(string.Join(separator, cells.Select(c => Quote(c, separator))) + "\r\n");

        Row("Result", "File", "Folder", "Type", "Modified", "Matches in file", "Where", "Text");
        foreach (var hit in hits)
            foreach (var snippet in hit.Snippets)
                Row("Match", Path.GetFileName(hit.Path), Path.GetDirectoryName(hit.Path) ?? "", hit.TypeLabel,
                    hit.Modified == DateTime.MinValue ? "" : hit.Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    hit.Matches.ToString(CultureInfo.InvariantCulture), snippet.Location ?? "", snippet.Text);
        foreach (var problem in problems)
            Row("Not fully searched", Path.GetFileName(problem.Path), Path.GetDirectoryName(problem.Path) ?? "",
                Path.GetExtension(problem.Path).TrimStart('.').ToUpperInvariant(), "", "", "", problem.Message);
    }

    private static string Quote(string cell, string separator)
    {
        // Text from someone's documents must not run as a formula when the list is opened in Excel.
        if (cell.Length > 0 && cell[0] is '=' or '+' or '-' or '@' or '\t' or '\r') cell = "'" + cell;
        return cell.AsSpan().IndexOfAny('"', '\r', '\n') >= 0 || cell.Contains(separator)
            ? "\"" + cell.Replace("\"", "\"\"") + "\""
            : cell;
    }
}
