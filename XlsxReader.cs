using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DriveTextSearch;

/// <summary>Reads modern Excel workbooks (.xlsx, .xlsm …) sheet by sheet, showing numbers and dates as Excel does.</summary>
internal static partial class XlsxReader
{
    [GeneratedRegex(@"^xl/(comments[^/]*|comments/[^/]+|drawings/drawing\d+)\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraTextRegex();

    [GeneratedRegex(@"_x([0-9A-Fa-f]{4})_")]
    private static partial Regex EscapeRegex();

    public static IEnumerable<TextSegment> Read(string path, CultureInfo culture)
    {
        using var zip = TextExtractor.OpenZip(path);
        var (sheets, date1904) = ReadWorkbook(zip);
        if (sheets.Count == 0) throw new UnsupportedContentException("No worksheets found inside the file (damaged?).");

        var strings = ReadSharedStrings(zip);
        var formats = ReadCellFormats(zip);
        foreach (var (name, entry) in sheets)
            foreach (var segment in ReadSheet(name, entry, strings, formats, date1904, culture))
                yield return segment;

        foreach (var entry in zip.Entries.Where(e => ExtraTextRegex().IsMatch(e.FullName)))
        {
            var sb = new StringBuilder();
            TextExtractor.AppendXmlText(entry, sb, onlyTextElements: true);
            if (sb.Length > 0) yield return new TextSegment("Comment or text box", sb.ToString());
        }
    }

    private static (List<(string Name, ZipArchiveEntry Entry)>, bool Date1904) ReadWorkbook(ZipArchive zip)
    {
        var targets = new Dictionary<string, string>();
        if (zip.GetEntry("xl/_rels/workbook.xml.rels") is { } rels)
        {
            using var r = TextExtractor.OpenXml(rels);
            while (r.Read())
                if (r is { NodeType: XmlNodeType.Element, LocalName: "Relationship" } && r.GetAttribute("Id") is { } id)
                    targets[id] = r.GetAttribute("Target") ?? "";
        }

        var sheets = new List<(string, ZipArchiveEntry)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool date1904 = false;
        if (zip.GetEntry("xl/workbook.xml") is { } workbook)
        {
            using var r = TextExtractor.OpenXml(workbook);
            while (r.Read())
            {
                if (r.NodeType != XmlNodeType.Element) continue;
                if (r.LocalName == "workbookPr") date1904 = r.GetAttribute("date1904") is "1" or "true";
                if (r.LocalName != "sheet") continue;

                string name = r.GetAttribute("name") ?? "";
                string? id = null;
                while (r.MoveToNextAttribute())
                    if (r.LocalName == "id" && r.Prefix.Length > 0) id = r.Value;
                if (id is null || !targets.TryGetValue(id, out var target)) continue;
                string full = target.StartsWith('/') ? target[1..] : "xl/" + target;
                if (zip.GetEntry(full) is { } entry && used.Add(entry.FullName)) sheets.Add((name, entry));
            }
        }

        // Sheets the index doesn't mention (or an index we couldn't follow).
        foreach (var e in zip.Entries)
            if (e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.IndexOf('/', "xl/worksheets/".Length) < 0 && used.Add(e.FullName))
                sheets.Add((Path.GetFileNameWithoutExtension(e.Name), e));
        return (sheets, date1904);
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var result = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is not { } entry) return result;
        using var r = TextExtractor.OpenXml(entry);
        while (r.Read())
            if (r is { NodeType: XmlNodeType.Element, LocalName: "si" })
                result.Add(ReadRichText(r));
        return result;
    }

    /// <summary>Joins the &lt;t&gt; parts of the current element, leaving out Japanese reading aids (rPh).</summary>
    private static string ReadRichText(XmlReader r)
    {
        if (r.IsEmptyElement) return "";
        int depth = r.Depth;
        var sb = new StringBuilder();
        bool inText = false, phonetic = false;
        while (r.Read() && r.Depth > depth)
        {
            if (r.LocalName == "rPh" && !r.IsEmptyElement) phonetic = r.NodeType == XmlNodeType.Element;
            else if (r.LocalName == "t" && !r.IsEmptyElement) inText = r.NodeType == XmlNodeType.Element;
            else if (inText && !phonetic) sb.Append(r.Value);
        }
        return Unescape(sb.ToString());
    }

    private static string Unescape(string s) => !s.Contains("_x", StringComparison.Ordinal) ? s
        : EscapeRegex().Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    private static List<string?> ReadCellFormats(ZipArchive zip)
    {
        var result = new List<string?>();
        if (zip.GetEntry("xl/styles.xml") is not { } entry) return result;
        var custom = new Dictionary<int, string>();
        bool inCellXfs = false;
        using var r = TextExtractor.OpenXml(entry);
        while (r.Read())
        {
            if (r.LocalName == "cellXfs") inCellXfs = r.NodeType == XmlNodeType.Element && !r.IsEmptyElement;
            if (r.NodeType != XmlNodeType.Element || !int.TryParse(r.GetAttribute("numFmtId"), out int id)) continue;
            if (r.LocalName == "numFmt") custom[id] = r.GetAttribute("formatCode") ?? "";
            else if (r.LocalName == "xf" && inCellXfs) result.Add(CellFormat.Code(id, custom));
        }
        return result;
    }

    private static IEnumerable<TextSegment> ReadSheet(string name, ZipArchiveEntry entry, List<string> strings,
        List<string?> formats, bool date1904, CultureInfo culture)
    {
        var sheet = new SheetTextBuilder($"Sheet \"{name}\"");
        string type = "n", value = "";
        int style = 0;
        bool inValue = false;
        using var r = TextExtractor.OpenXml(entry);
        while (r.Read())
        {
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    if (r.LocalName == "c")
                    {
                        type = r.GetAttribute("t") ?? "n";
                        _ = int.TryParse(r.GetAttribute("s"), out style);
                        value = "";
                    }
                    else if (r.LocalName == "v") inValue = !r.IsEmptyElement;
                    else if (r.LocalName == "is") sheet.AddCell(ReadRichText(r));
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (inValue) value += r.Value;
                    break;
                case XmlNodeType.EndElement:
                    if (r.LocalName == "v") inValue = false;
                    else if (r.LocalName == "c" && value.Length > 0) AddCell();
                    else if (r.LocalName == "row")
                    {
                        sheet.EndRow();
                        if (sheet.IsFull) yield return sheet.Take();
                    }
                    break;
            }
        }
        yield return sheet.Take();

        void AddCell()
        {
            switch (type)
            {
                case "s":
                    if (int.TryParse(value, out int i) && i >= 0 && i < strings.Count) sheet.AddCell(strings[i]);
                    break;
                case "b":
                    sheet.AddCell(value == "1" ? "TRUE" : "FALSE");
                    break;
                case "n" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number):
                    var (display, variants) = CellFormat.Render(number, style < formats.Count && style >= 0 ? formats[style] : null, date1904, culture);
                    sheet.AddCell(display, variants);
                    break;
                default: // text results of formulas, errors, ISO dates
                    sheet.AddCell(Unescape(value));
                    break;
            }
        }
    }
}
