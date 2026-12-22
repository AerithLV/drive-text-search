using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DriveTextSearch;

/// <summary>A chunk of extracted text, optionally tagged with where it came from (e.g. "Page 3").</summary>
/// <param name="Variants">The same content written in other ways (an unformatted number, a word without its
/// line-end hyphen, …). Searched one by one, and only if <paramref name="Text"/> has no match.</param>
internal sealed record TextSegment(string? Location, string Text, IReadOnlyList<string>? Variants = null);

/// <summary>Thrown for files we recognise but deliberately can't search (password-protected, too big, …).</summary>
internal sealed class UnsupportedContentException(string message) : Exception(message);

/// <param name="UseOcr">Run OCR on PDF pages that contain no real text (scans).</param>
/// <param name="Activity">Receives short progress messages such as "OCR page 2 of 10".</param>
/// <param name="Note">Receives a message when part of a file couldn't be searched.</param>
internal sealed record ExtractOptions(bool UseOcr, Action<string>? Activity = null, Action<string>? Note = null);

internal static class TextExtractor
{
    private const long MaxTextBytes = 100L * 1024 * 1024;   // plain text / rtf
    private const long MaxBinaryBytes = 300L * 1024 * 1024; // .doc .xls .ppt .msg
    private const long MaxImageBytes = 200L * 1024 * 1024;  // images for OCR

    /// <summary>A PDF page with fewer real characters than this is treated as a scan and OCR'd.</summary>
    private const int MinTextCharsPerPage = 25;

    /// <summary>A page-sized picture with fewer real characters than this on top is treated as a scan too.</summary>
    private const int MaxTextCharsOnScan = 400;

    /// <summary>Some formats are read bit by bit while the result is being looped over.</summary>
    public static IEnumerable<TextSegment> Extract(string path, FileKind kind, ExtractOptions options, CancellationToken ct)
    {
        var declared = kind;
        if (kind is not (FileKind.PlainText or FileKind.Html or FileKind.Xml or FileKind.Pdf or FileKind.Image))
            kind = Sniff(path, kind);

        return kind switch
        {
            FileKind.PlainText when declared != FileKind.PlainText => ExtractMisnamed(path, options, ct),
            FileKind.PlainText => Single(DecodeText(ReadAllBytesShared(path, MaxTextBytes))),
            FileKind.Html => [HtmlText.ToSegment(null, DecodeMarkup(ReadAllBytesShared(path, MaxTextBytes)))],
            FileKind.Xml => ExtractXml(path),
            FileKind.Pdf => ExtractPdf(path, options, ct),
            FileKind.WordOpenXml => ExtractWordXml(path),
            FileKind.Ole => ExtractOle(path, declared, options),
            FileKind.Rtf => Single(RtfText.ToPlainText(Encoding.Latin1.GetString(ReadAllBytesShared(path, MaxTextBytes)))),
            FileKind.OpenDocument => ExtractOpenDocument(path),
            FileKind.ExcelOpenXml => XlsxReader.Read(path, CultureInfo.CurrentCulture),
            FileKind.PowerPointOpenXml => ExtractPptx(path),
            FileKind.Email => ExtractEmail(path, options, ct),
            FileKind.Epub => EpubReader.Read(path),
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
            return declared switch
            {
                FileKind.OpenDocument or FileKind.ExcelOpenXml or FileKind.PowerPointOpenXml or FileKind.Epub => declared,
                FileKind.ExcelBinary => FileKind.ExcelOpenXml,
                FileKind.PowerPointBinary => FileKind.PowerPointOpenXml,
                _ => FileKind.WordOpenXml,
            };

        if (n >= 5 && h[0] == '{' && h[1] == '\\' && h[2] == 'r' && h[3] == 't' && h[4] == 'f')
            return FileKind.Rtf;

        if (n >= 8 && h[0] == 0xD0 && h[1] == 0xCF && h[2] == 0x11 && h[3] == 0xE0 &&
            h[4] == 0xA1 && h[5] == 0xB1 && h[6] == 0x1A && h[7] == 0xE1)
            return FileKind.Ole; // legacy Office, Outlook, or a password-protected modern Office file

        if (n == 0)
            return FileKind.PlainText; // empty file

        // Excel 2-4 files, and Excel 5 ones without the usual container, start with a bare BOF record.
        if (declared == FileKind.ExcelBinary && n >= 4 && h[0] == 9 && h[1] is 0 or 2 or 4 or 8 && h[3] == 0)
            throw new UnsupportedContentException("Excel 4 or older format (not supported).");

        return declared switch
        {
            FileKind.Email => FileKind.Email,
            // e.g. a web page or plain text saved as .doc or .xls
            FileKind.WordBinary or FileKind.Rtf or FileKind.ExcelBinary or FileKind.OutlookMessage => FileKind.PlainText,
            _ => throw new UnsupportedContentException("File content doesn't match its extension (damaged?)."),
        };
    }

    // ---------------------------------------------------------------- legacy Office and Outlook

    private static IEnumerable<TextSegment> ExtractOle(string path, FileKind declared, ExtractOptions options)
    {
        byte[] data = ReadAllBytesShared(path, MaxBinaryBytes);
        CompoundFile cf;
        try
        {
            cf = new CompoundFile(data);
        }
        catch (Exception)
        {
            if (declared == FileKind.WordBinary) return Single(WordBinaryReader.ExtractPrintableRuns(data));
            throw new UnsupportedContentException("File is damaged.");
        }

        // Go by what's inside rather than by the name.
        if (cf.HasRootStream("EncryptedPackage")) throw new UnsupportedContentException("Password-protected document.");
        if (cf.HasRootStream("WordDocument")) return Single(WordBinaryReader.ExtractText(cf));
        if ((cf.ReadRootStream("Workbook") ?? cf.ReadRootStream("Book")) is { } workbook)
            return XlsReader.Read(workbook, CultureInfo.CurrentCulture);
        if (cf.HasRootStream("PowerPoint Document") || declared == FileKind.PowerPointBinary) return PptReader.Read(cf);
        if (cf.HasRootStream("__properties_version1.0")) return EmailReader.ReadMsg(cf, options);
        throw new UnsupportedContentException("Old or unknown document format (not supported).");
    }

    // ---------------------------------------------------------------- email

    private static List<TextSegment> ExtractEmail(string path, ExtractOptions options, CancellationToken ct)
    {
        using var fs = OpenShared(path);
        if (fs.Length > MaxBinaryBytes)
            throw new UnsupportedContentException($"Skipped: file is larger than {MaxBinaryBytes / (1024 * 1024)} MB.");
        return EmailReader.ReadEml(fs, options, ct);
    }

    // ---------------------------------------------------------------- plain text, HTML, XML

    /// <summary>Text with a document's extension: "Save as web page" from Word or Excel, exports from websites, …</summary>
    private static List<TextSegment> ExtractMisnamed(string path, ExtractOptions options, CancellationToken ct)
    {
        byte[] data = ReadAllBytesShared(path, MaxTextBytes);
        string start = Encoding.Latin1.GetString(data, 0, Math.Min(data.Length, 4096)).Replace("\0", "");
        if (start.TrimStart().StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase))
            return ExtractEmail(path, options, ct); // "single file web page"
        if (start.Contains("<html", StringComparison.OrdinalIgnoreCase) || start.Contains("<table", StringComparison.OrdinalIgnoreCase))
            return [HtmlText.ToSegment(null, DecodeMarkup(data))];
        return Single(DecodeText(data));
    }

    private static List<TextSegment> ExtractXml(string path)
    {
        string xml = DecodeMarkup(ReadAllBytesShared(path, MaxTextBytes));
        return [new TextSegment(null, xml, [HtmlText.ToPlainText(xml, isXml: true, out _)])];
    }

    private static readonly Regex CharsetRegex = new(@"(?:charset|encoding)\s*=\s*[""']?([\w.:-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Like DecodeText, but believes the page's own "charset=" when the bytes aren't UTF-8.</summary>
    internal static string DecodeMarkup(byte[] data, Encoding? fallback = null) =>
        DecodeText(data, DeclaredCharset(data) ?? fallback);

    /// <summary>The "charset=" written in a web page. Null for UTF-8 and UTF-16, which are recognised from the bytes.</summary>
    internal static Encoding? DeclaredCharset(byte[] data)
    {
        var declared = CharsetRegex.Match(Encoding.Latin1.GetString(data, 0, Math.Min(data.Length, 2048)));
        if (!declared.Success) return null;
        try
        {
            var named = Encoding.GetEncoding(declared.Groups[1].Value);
            return named.CodePage is 65001 or 1200 or 1201 ? null : named;
        }
        catch (ArgumentException)
        {
            return null; // unknown name
        }
    }

    private static string DecodeText(byte[] b, Encoding? fallback = null)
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
            return (fallback ?? Encoding.GetEncoding(1252)).GetString(b); // typical "ANSI" Windows text
        }
    }

    // ---------------------------------------------------------------- PDF

    private static List<TextSegment> ExtractPdf(string path, ExtractOptions options, CancellationToken ct)
    {
        var result = new List<TextSegment>();
        var indexByPage = new Dictionary<int, int>();
        var toOcr = new List<int>();
        var pictures = new HashSet<int>(); // pages that really show something we can't read as text

        using (var fs = OpenShared(path))
        using (var doc = UglyToad.PdfPig.PdfDocument.Open(fs))
        {
            foreach (var page in doc.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                string text;
                try
                {
                    text = PageText(page);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    text = page.Text;
                }

                indexByPage[page.Number] = result.Count;
                result.Add(JoinHyphenated($"Page {page.Number}", text));

                int chars = CountRealChars(text);
                bool scan = LooksScanned(page, chars);
                if (scan || chars < MinTextCharsPerPage) toOcr.Add(page.Number);
                if (scan || (chars < MinTextCharsPerPage && HasPictures(page))) pictures.Add(page.Number);
            }
        }

        bool anyText = result.Any(s => CountRealChars(s.Text) > 0);
        if (toOcr.Count == 0) return result;

        if (!options.UseOcr || !WindowsOcr.IsAvailable)
        {
            string fix = !options.UseOcr
                ? "Tick \"Read scanned PDFs (OCR)\" to search "
                : "Windows OCR isn't available. Add a language with OCR in Settings › Time & language › Language & region to search ";
            if (!anyText)
                options.Note?.Invoke("Scanned image PDF (no text inside). " + fix + "it.");
            else if (pictures.Count > 0)
                options.Note?.Invoke($"Partly searched: {PageList(pictures)} looked scanned. " + fix + "everything.");
            return result;
        }

        Dictionary<int, string> ocrText;
        var failed = new List<int>();
        try
        {
            ocrText = WindowsOcr.RecognizePdfPages(path, toOcr, failed, ct,
                (done, total) => options.Activity?.Invoke($"OCR page {done} of {total}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep whatever real text the PDF had.
            if (!anyText) throw new UnsupportedContentException("Scanned PDF, but OCR failed: " + ex.Message);
            if (pictures.Count > 0)
                options.Note?.Invoke($"Partly searched: OCR failed on {PageList(pictures)} ({ex.Message}).");
            return result;
        }

        foreach (var (pageNumber, text) in ocrText)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            anyText = true;
            int i = indexByPage[pageNumber];
            result[i] = JoinHyphenated($"Page {pageNumber} (scanned — read by OCR)", result[i].Text + "\n" + text);
        }
        if (failed.Count > 0)
            options.Note?.Invoke($"{(anyText ? "Partly searched" : "Not searched")}: OCR failed on {PageList(failed)}.");
        else if (!anyText)
            options.Note?.Invoke("Scanned image PDF, but OCR couldn't read any text from it.");
        return result;
    }

    /// <summary>The page's words, with a line break wherever the next word is on another line.</summary>
    private static string PageText(UglyToad.PdfPig.Content.Page page)
    {
        var sb = new StringBuilder();
        UglyToad.PdfPig.Content.Word? previous = null;
        foreach (var word in page.GetWords())
        {
            if (previous is not null)
            {
                double height = Math.Max(1, Math.Abs(previous.BoundingBox.Height));
                double moved = Math.Abs(word.Letters[0].StartBaseLine.Y - previous.Letters[^1].StartBaseLine.Y);
                sb.Append(moved > height * 0.5 ? '\n' : ' ');
            }
            sb.Append(word.Text);
            previous = word;
        }
        return sb.ToString();
    }

    private static readonly Regex LineEndHyphen = new(@"(?<=\p{L})[-\u2010\u00AD][ \t]*\n\s*(?=\p{Ll})", RegexOptions.Compiled);

    /// <summary>"infor-⏎mation" is searched as "information", and also as "infor-mation" in case the hyphen
    /// belongs there ("well-⏎known").</summary>
    private static TextSegment JoinHyphenated(string location, string text)
    {
        string joined = LineEndHyphen.Replace(text, "");
        return joined.Length == text.Length
            ? new TextSegment(location, text)
            : new TextSegment(location, joined, [LineEndHyphen.Replace(text, "-")]);
    }

    /// <summary>True for a page-sized picture with only a little ordinary text on it, such as a scanner app's footer.
    /// Scans that already come with (invisible) recognised text don't need OCR again.</summary>
    private static bool LooksScanned(UglyToad.PdfPig.Content.Page page, int textChars)
    {
        if (textChars >= MaxTextCharsOnScan) return false;
        try
        {
            double pageArea = page.Width * page.Height;
            double covered = page.GetImages().Sum(i => Math.Abs(i.BoundingBox.Width * i.BoundingBox.Height));
            if (pageArea <= 0 || covered < pageArea * 0.5) return false;
            return !page.Letters.Any(l => l.RenderingMode == UglyToad.PdfPig.Core.TextRenderingMode.Neither);
        }
        catch (Exception)
        {
            return false; // an odd picture; pages with next to no text get OCR anyway
        }
    }

    private static bool HasPictures(UglyToad.PdfPig.Content.Page page)
    {
        try { return page.NumberOfImages > 0 || page.Paths.Count > 0; }
        catch (Exception) { return true; }
    }

    private static string PageList(IEnumerable<int> pages)
    {
        var list = pages.Order().ToList();
        string shown = string.Join(", ", list.Take(10));
        return list.Count == 1 ? "page " + shown : "pages " + shown + (list.Count > 10 ? $" and {list.Count - 10} more" : "");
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

    private static List<TextSegment> ExtractOpenDocument(string path)
    {
        using var zip = OpenZip(path);
        var content = zip.GetEntry("content.xml")
            ?? throw new UnsupportedContentException("No content.xml inside the file (password-protected or damaged?).");
        var result = Single(ReadXmlText(content, onlyTextElements: false));
        if (zip.GetEntry("styles.xml") is { } styles)
        {
            var sb = new StringBuilder();
            AppendXmlText(styles, sb, onlyTextElements: false, onlyInside: "master-styles");
            if (!string.IsNullOrWhiteSpace(sb.ToString())) result.Add(new TextSegment("Header or footer", sb.ToString()));
        }
        return result;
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
    /// &lt;t&gt; elements is kept (w:t, a:t, x:t in Office Open XML). Otherwise all text nodes are kept (OpenDocument),
    /// optionally only those within the element named <paramref name="onlyInside"/>.
    /// </summary>
    internal static void AppendXmlText(ZipArchiveEntry entry, StringBuilder sb, bool onlyTextElements, string? onlyInside = null)
    {
        if (entry.Length > 1024L * 1024 * 1024)
            throw new UnsupportedContentException("Embedded document part is unreasonably large.");

        using var r = OpenXml(entry);
        int inText = 0;
        int insideDepth = onlyInside is null ? 0 : -1;
        int fallbackDepth = -1;
        while (r.Read())
        {
            // Text boxes are stored twice: for new Word versions, and as a "Fallback" for old ones.
            if (fallbackDepth >= 0)
            {
                if (r.NodeType == XmlNodeType.EndElement && r.Depth == fallbackDepth) fallbackDepth = -1;
                continue;
            }
            if (r is { NodeType: XmlNodeType.Element, LocalName: "Fallback", IsEmptyElement: false } &&
                r.NamespaceURI.Contains("markup-compatibility", StringComparison.Ordinal))
            {
                fallbackDepth = r.Depth;
                continue;
            }
            if (onlyInside is not null && r.LocalName == onlyInside && !r.IsEmptyElement)
            {
                insideDepth = r.NodeType == XmlNodeType.Element ? r.Depth : -1;
                continue;
            }
            if (insideDepth < 0) continue;

            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    switch (r.LocalName)
                    {
                        case "t" when !r.IsEmptyElement: inText++; break;
                        case "tab": sb.Append('\t'); break;
                        case "br" or "cr" or "line-break": sb.Append('\n'); break;
                        case "noBreakHyphen": sb.Append('-'); break;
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

    internal static XmlReader OpenXml(ZipArchiveEntry entry) => XmlReader.Create(entry.Open(), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = true,
    });

    internal static ZipArchive OpenZip(string path)
    {
        var fs = OpenShared(path);
        try
        {
            return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException)
        {
            fs.Dispose();
            throw new UnsupportedContentException("File is damaged or not a valid document.");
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
