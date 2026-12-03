using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DriveTextSearch;

/// <summary>A chunk of extracted text, optionally tagged with where it came from (e.g. "Page 3").</summary>
internal sealed record TextSegment(string? Location, string Text);

/// <summary>Thrown for files we recognise but deliberately can't search (password-protected, too big, …).</summary>
internal sealed class UnsupportedContentException(string message) : Exception(message);

/// <param name="UseOcr">Run OCR on PDF pages that contain no real text (scans).</param>
/// <param name="Activity">Receives short progress messages such as "OCR page 2 of 10".</param>
internal sealed record ExtractOptions(bool UseOcr, Action<string>? Activity = null);

internal static class TextExtractor
{
    private const long MaxTextBytes = 100L * 1024 * 1024;   // plain text / rtf
    private const long MaxBinaryBytes = 300L * 1024 * 1024; // .doc
    private const long MaxImageBytes = 200L * 1024 * 1024;  // images for OCR

    /// <summary>A PDF page with fewer real characters than this is treated as a scan and OCR'd.</summary>
    private const int MinTextCharsPerPage = 25;

    public static List<TextSegment> Extract(string path, FileKind kind, ExtractOptions options, CancellationToken ct)
    {
        if (kind is not (FileKind.PlainText or FileKind.Pdf or FileKind.Image))
            kind = Sniff(path, kind);

        return kind switch
        {
            FileKind.PlainText => Single(DecodeText(ReadAllBytesShared(path, MaxTextBytes))),
            FileKind.Pdf => ExtractPdf(path, options, ct),
            FileKind.WordOpenXml => ExtractWordXml(path),
            FileKind.WordBinary => Single(WordBinaryReader.ExtractText(ReadAllBytesShared(path, MaxBinaryBytes))),
            FileKind.Rtf => Single(RtfText.ToPlainText(Encoding.Latin1.GetString(ReadAllBytesShared(path, MaxTextBytes)))),
            FileKind.OpenDocument => ExtractOpenDocument(path),
            FileKind.ExcelOpenXml => ExtractXlsx(path),
            FileKind.PowerPointOpenXml => ExtractPptx(path),
            FileKind.Image => ExtractImage(path, options, ct),
            _ => [],
        };
    }

    private static List<TextSegment> Single(string text) => [new TextSegment(null, text)];

    // ---------------------------------------------------------------- file sniffing

    /// <summary>Checks the real file signature, because files are often mis-named
    /// (e.g. an RTF or HTML file saved as ".doc").</summary>
    private static FileKind Sniff(string path, FileKind declared)
    {
        Span<byte> h = stackalloc byte[8];
        int n;
        using (var fs = OpenShared(path))
            n = fs.ReadAtLeast(h, 8, throwOnEndOfStream: false);

        if (n >= 4 && h[0] == '%' && h[1] == 'P' && h[2] == 'D' && h[3] == 'F')
            return FileKind.Pdf;

        if (n >= 4 && h[0] == 'P' && h[1] == 'K' && h[2] == 3 && h[3] == 4)
            return declared is FileKind.OpenDocument or FileKind.ExcelOpenXml or FileKind.PowerPointOpenXml
                ? declared
                : FileKind.WordOpenXml;

        if (n >= 5 && h[0] == '{' && h[1] == '\\' && h[2] == 'r' && h[3] == 't' && h[4] == 'f')
            return FileKind.Rtf;

        if (n >= 8 && h[0] == 0xD0 && h[1] == 0xCF && h[2] == 0x11 && h[3] == 0xE0 &&
            h[4] == 0xA1 && h[5] == 0xB1 && h[6] == 0x1A && h[7] == 0xE1)
        {
            // OLE container: legacy Word, or a password-protected modern Office file.
            if (declared is FileKind.WordBinary or FileKind.WordOpenXml)
                return FileKind.WordBinary;
            throw new UnsupportedContentException("Password-protected or old binary Office format (not supported).");
        }

        if (n == 0)
            return FileKind.PlainText; // empty file

        return declared switch
        {
            FileKind.WordBinary or FileKind.Rtf => FileKind.PlainText, // e.g. HTML/text saved as .doc
            _ => throw new UnsupportedContentException("File content doesn't match its extension (damaged?)."),
        };
    }

    // ---------------------------------------------------------------- plain text

    private static string DecodeText(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
            return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
            return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);

        // UTF-16 without a BOM: lots of zero bytes in one byte position.
        int sample = Math.Min(b.Length, 4096) & ~1;
        if (sample >= 16)
        {
            int zeroOdd = 0, zeroEven = 0;
            for (int i = 0; i < sample; i += 2)
            {
                if (b[i] == 0) zeroEven++;
                if (b[i + 1] == 0) zeroOdd++;
            }
            int pairs = sample / 2;
            if (zeroOdd > pairs * 0.4 && zeroEven < pairs * 0.05)
                return Encoding.Unicode.GetString(b, 0, b.Length & ~1);
            if (zeroEven > pairs * 0.4 && zeroOdd < pairs * 0.05)
                return Encoding.BigEndianUnicode.GetString(b, 0, b.Length & ~1);
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(b);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252).GetString(b); // typical "ANSI" Windows text
        }
    }

    // ---------------------------------------------------------------- PDF

    private static List<TextSegment> ExtractPdf(string path, ExtractOptions options, CancellationToken ct)
    {
        var result = new List<TextSegment>();
        var indexByPage = new Dictionary<int, int>();
        var scannedPages = new List<int>();

        using (var fs = OpenShared(path))
        using (var doc = UglyToad.PdfPig.PdfDocument.Open(fs))
        {
            foreach (var page in doc.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                string text;
                try
                {
                    text = string.Join(" ", page.GetWords().Select(w => w.Text));
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    text = page.Text;
                }

                indexByPage[page.Number] = result.Count;
                result.Add(new TextSegment($"Page {page.Number}", text));
                if (CountRealChars(text) < MinTextCharsPerPage)
                    scannedPages.Add(page.Number);
            }
        }

        if (scannedPages.Count == 0 || !options.UseOcr || !WindowsOcr.IsAvailable)
            return result;

        Dictionary<int, string> ocrText;
        try
        {
            ocrText = WindowsOcr.RecognizePdfPages(path, scannedPages, ct,
                (done, total) => options.Activity?.Invoke($"OCR page {done} of {total}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep whatever real text the PDF had; only complain if there was none at all.
            if (result.Any(s => CountRealChars(s.Text) > 0))
                return result;
            throw new UnsupportedContentException("Scanned PDF, but OCR failed: " + ex.Message);
        }

        foreach (var (pageNumber, text) in ocrText)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            int i = indexByPage[pageNumber];
            result[i] = new TextSegment($"Page {pageNumber} (scanned — read by OCR)",
                result[i].Text + "\n" + text);
        }
        return result;
    }

    // ---------------------------------------------------------------- images (OCR only)

    private static List<TextSegment> ExtractImage(string path, ExtractOptions options, CancellationToken ct)
    {
        if (!WindowsOcr.IsAvailable)
            throw new UnsupportedContentException("Images can only be searched with Windows OCR, which isn't available.");

        using (var fs = OpenShared(path))
        {
            if (fs.Length > MaxImageBytes)
                throw new UnsupportedContentException($"Skipped: image is larger than {MaxImageBytes / (1024 * 1024)} MB.");
        }

        options.Activity?.Invoke("OCR");
        var pages = WindowsOcr.RecognizeImage(path, ct,
            (done, total) => options.Activity?.Invoke($"OCR page {done} of {total}"));

        bool multiPage = pages.Count > 1;
        return pages
            .Select(p => new TextSegment(multiPage ? $"Page {p.Page} (image — read by OCR)" : "Image — read by OCR", p.Text))
            .ToList();
    }

    private static int CountRealChars(string text)
    {
        int count = 0;
        foreach (char c in text)
            if (char.IsLetterOrDigit(c)) count++;
        return count;
    }

    // ---------------------------------------------------------------- Office Open XML / OpenDocument (zip + xml)

    private static List<TextSegment> ExtractWordXml(string path)
    {
        using var zip = OpenZip(path);
        var parts = zip.Entries
            .Select(e => (Entry: e, Rank: WordPartRank(e.FullName)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => x.Rank).ThenBy(x => x.Entry.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parts.Count == 0)
            throw new UnsupportedContentException("No document text found inside the file (damaged?).");

        var sb = new StringBuilder();
        foreach (var (entry, _) in parts)
        {
            AppendXmlText(entry, sb, onlyTextElements: true);
            sb.Append('\n');
        }
        return Single(sb.ToString());
    }

    private static int WordPartRank(string name)
    {
        if (!name.StartsWith("word/", StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOf('/', 5) >= 0)
            return -1;

        string f = name[5..];
        if (f.StartsWith("document", StringComparison.OrdinalIgnoreCase)) return 0;
        if (f.StartsWith("header", StringComparison.OrdinalIgnoreCase)) return 1;
        if (f.StartsWith("footer", StringComparison.OrdinalIgnoreCase)) return 2;
        if (f.StartsWith("footnotes", StringComparison.OrdinalIgnoreCase)) return 3;
        if (f.StartsWith("endnotes", StringComparison.OrdinalIgnoreCase)) return 4;
        if (f.StartsWith("comments", StringComparison.OrdinalIgnoreCase)) return 5;
        return -1;
    }

    private static readonly Regex SlideRegex = new(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotesRegex = new(@"^ppt/notesSlides/notesSlide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<TextSegment> ExtractPptx(string path)
    {
        using var zip = OpenZip(path);
        var result = new List<TextSegment>();

        foreach (var (entry, num) in NumberedEntries(zip, SlideRegex))
            result.Add(new TextSegment($"Slide {num}", ReadXmlText(entry, onlyTextElements: true)));

        foreach (var (entry, _) in NumberedEntries(zip, NotesRegex))
            result.Add(new TextSegment("Speaker notes", ReadXmlText(entry, onlyTextElements: true)));

        return result;
    }

    private static List<TextSegment> ExtractXlsx(string path)
    {
        using var zip = OpenZip(path);
        var sb = new StringBuilder();
        foreach (var entry in zip.Entries)
        {
            string n = entry.FullName;
            bool wanted = n.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase) ||
                          (n.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                           n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                           n.IndexOf('/', "xl/worksheets/".Length) < 0);
            if (wanted)
            {
                AppendXmlText(entry, sb, onlyTextElements: true);
                sb.Append('\n');
            }
        }
        return Single(sb.ToString());
    }

    private static List<TextSegment> ExtractOpenDocument(string path)
    {
        using var zip = OpenZip(path);
        var content = zip.GetEntry("content.xml")
            ?? throw new UnsupportedContentException("No content.xml inside the file (password-protected or damaged?).");
        return Single(ReadXmlText(content, onlyTextElements: false));
    }

    private static IEnumerable<(ZipArchiveEntry Entry, int Number)> NumberedEntries(ZipArchive zip, Regex regex) =>
        zip.Entries
            .Select(e => (Entry: e, Match: regex.Match(e.FullName)))
            .Where(x => x.Match.Success)
            .Select(x => (x.Entry, Number: int.TryParse(x.Match.Groups[1].Value, out int v) ? v : 0))
            .OrderBy(x => x.Number)
            .ToList();

    private static string ReadXmlText(ZipArchiveEntry entry, bool onlyTextElements)
    {
        var sb = new StringBuilder();
        AppendXmlText(entry, sb, onlyTextElements);
        return sb.ToString();
    }

    /// <summary>
    /// Streams text out of an XML part. With <paramref name="onlyTextElements"/> only the content of
    /// &lt;t&gt; elements is kept (w:t, a:t, x:t in Office Open XML). Otherwise all text nodes are kept (OpenDocument).
    /// </summary>
    private static void AppendXmlText(ZipArchiveEntry entry, StringBuilder sb, bool onlyTextElements)
    {
        if (entry.Length > 1024L * 1024 * 1024)
            throw new UnsupportedContentException("Embedded document part is unreasonably large.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        using var stream = entry.Open();
        using var r = XmlReader.Create(stream, settings);
        int inText = 0;
        while (r.Read())
        {
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    switch (r.LocalName)
                    {
                        case "t" when !r.IsEmptyElement: inText++; break;
                        case "tab": sb.Append('\t'); break;
                        case "br" or "cr" or "line-break": sb.Append('\n'); break;
                        case "s" when !onlyTextElements: sb.Append(' '); break; // ODF <text:s/>
                    }
                    break;

                case XmlNodeType.EndElement:
                    switch (r.LocalName)
                    {
                        case "t": if (inText > 0) inText--; break;
                        case "p" or "h" or "si": sb.Append('\n'); break;
                        case "tc" or "table-cell": sb.Append('\t'); break;
                    }
                    break;

                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (!onlyTextElements || inText > 0)
                        sb.Append(r.Value);
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- IO helpers

    /// <summary>Opens a file for reading even if another program (e.g. Word) has it open.</summary>
    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);

    private static ZipArchive OpenZip(string path)
    {
        var fs = OpenShared(path);
        try
        {
            return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException)
        {
            fs.Dispose();
            throw new UnsupportedContentException("File is damaged or not a valid Office document.");
        }
    }

    private static byte[] ReadAllBytesShared(string path, long maxBytes)
    {
        using var fs = OpenShared(path);
        if (fs.Length > maxBytes)
            throw new UnsupportedContentException($"Skipped: file is larger than {maxBytes / (1024 * 1024)} MB.");
        var buffer = new byte[fs.Length];
        fs.ReadExactly(buffer);
        return buffer;
    }
}
