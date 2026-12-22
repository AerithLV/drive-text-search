using System.Globalization;
using System.Text;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace DriveTextSearch.Tests;

public sealed class SearchTests : IDisposable
{
    private readonly Sandbox _box = new();
    public void Dispose() => _box.Dispose();

    private void Finds(int count, string query) => Assert.Equal(count, _box.Search(query).Matches);

    // ------------------------------------------------------------------ matching

    [Fact]
    public void Quotes_dashes_and_line_breaks_dont_matter()
    {
        _box.Text("a.txt", "We don’t\r\n  know – yet");
        Finds(1, "don't know - yet");
    }

    [Fact]
    public void Accents_are_ignored_only_on_request()
    {
        _box.Text("a.txt", "The Café in Łódź, straße");
        Assert.Equal(0, _box.Search("cafe").Matches);
        Assert.Equal(1, _box.Search("cafe", accents: true).Matches);
        Assert.Equal(1, _box.Search("lodz", accents: true).Matches);
        Assert.Equal(1, _box.Search("strasse", accents: true).Matches);
        Assert.Equal(1, _box.Search("çafé", accents: true).Matches);
        // The preview keeps the accents.
        Assert.Contains("Café in Łódź", _box.Search("cafe", accents: true).Hits[0].Snippets[0].Text);
    }

    [Fact]
    public void Accent_matches_point_at_the_original_text()
    {
        var matcher = new TextMatcher(new SearchOptions("strasse", false, false, FileCategory.Text, false, IgnoreAccents: true));
        Assert.Equal([(5, 6)], matcher.Find("éß a straße!".Substring(0, 5) + "straße!"));
    }

    [Fact]
    public void Whole_word_and_match_case()
    {
        _box.Text("a.txt", "Cat concat CAT");
        Assert.Equal(3, _box.Search("cat").Matches);
        Assert.Equal(2, _box.Search("cat", wholeWord: true).Matches);
        Assert.Equal(1, _box.Search("Cat", matchCase: true).Matches);
    }

    // ------------------------------------------------------------------ web pages

    [Fact]
    public void Html_is_searched_as_the_reader_sees_it()
    {
        _box.Text("a.html", "<style>.hidden{}</style><p>Caf&eacute; Ben &amp; Jerry is <b>very</b> good, 3 < 5</p><p>next</p><a href='https://example.org/x'>link</a>");
        Finds(1, "is very good");
        Finds(1, "Ben & Jerry");
        Finds(1, "Café");
        Finds(1, "3 < 5 next".Replace(" next", ""));
        Finds(0, "goodnext");
        Finds(0, "hidden");
        Finds(1, "example.org"); // links still count
    }

    [Fact]
    public void Html_charset_is_respected()
    {
        _box.Bytes("a.html", Encoding.Latin1.GetBytes("<meta charset=windows-1251><p>\xcf\xf0\xe8\xe2\xe5\xf2</p>"));
        Finds(1, "Привет");
    }

    [Fact]
    public void Xml_finds_both_code_and_decoded_text()
    {
        _box.Text("a.xml", "<note kind='memo'><to>Ben &amp; Jerry</to></note>");
        Finds(1, "Ben & Jerry");
        Finds(1, "kind='memo'");
    }

    [Fact]
    public void Web_page_named_xls_or_doc_is_read()
    {
        _box.Text("a.xls", "<html><table><tr><td>one</td><td>caf&eacute;</td></tr></table></html>").Text("b.doc", "<html><i>one</i> café</html>");
        Finds(2, "one café");
    }

    // ------------------------------------------------------------------ Word-style documents

    private const string W = "xmlns:w='urn:w' xmlns:mc='http://schemas.openxmlformats.org/markup-compatibility/2006'";

    [Fact]
    public void Docx_non_breaking_hyphen_and_text_box()
    {
        _box.Zip("a.docx", ("word/document.xml",
            $"<w:document {W}><w:p><w:t>555</w:t><w:noBreakHyphen/><w:t>1234</w:t></w:p><w:p><mc:AlternateContent>" +
            "<mc:Choice><w:p><w:t>boxtext</w:t></w:p></mc:Choice><mc:Fallback><w:p><w:t>boxtext</w:t></w:p></mc:Fallback>" +
            "</mc:AlternateContent></w:p><w:p><w:t>after the box</w:t></w:p></w:document>"));
        Finds(1, "555-1234");
        Finds(1, "boxtext");
        Finds(1, "after the box");
    }

    [Fact]
    public void Odt_header_and_footer()
    {
        _box.Zip("a.odt", ("content.xml", "<o xmlns:text='t'><text:p>body</text:p></o>"),
            ("styles.xml", "<o xmlns:text='t' xmlns:office='x'><office:styles><text:p>stylejunk</text:p></office:styles>" +
                           "<office:master-styles><text:p>footerword</text:p></office:master-styles></o>"));
        Finds(1, "body");
        Finds(1, "footerword");
        Finds(0, "stylejunk");
    }

    [Fact]
    public void Rtf_text_box_is_read_once()
    {
        _box.Text("a.rtf", @"{\rtf1\ansi Hello {\b wor}ld\par{\shp{\*\shpinst\shpleft10{\sp{\sn junkname}{\sv 1}}{\shptxt boxed words\par}}" +
                           @"{\shprslt{\*\do{\dptxbxtext boxed words}}}}{\*\unknown secret}after}");
        Finds(1, "hello world");
        Finds(1, "boxed words");
        Finds(0, "junkname");
        Finds(0, "secret");
        Finds(1, "after");
    }

    [Fact]
    public void Old_word_fallback_keeps_curly_quotes() =>
        Assert.Contains("don't know", TextNormalizer.Normalize(
            WordBinaryReader.ExtractPrintableRuns(Encoding.Latin1.GetBytes("\x01We don\x92t know\x02"))));

    // ------------------------------------------------------------------ Excel

    [Fact]
    public void Xlsx_numbers_dates_and_formulas()
    {
        const string x = "xmlns='urn:x'";
        _box.Zip("a.xlsx",
            ("xl/workbook.xml", $"<workbook {x} xmlns:r='urn:r'><sheets><sheet name='Bills' r:id='r1'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<R><Relationship Id='r1' Target='worksheets/sheet1.xml'/></R>"),
            ("xl/styles.xml", $"<s {x}><numFmts><numFmt numFmtId='164' formatCode='\"$\"#,##0.00'/></numFmts>" +
                              "<cellStyleXfs><xf numFmtId='9'/></cellStyleXfs><cellXfs><xf numFmtId='0'/><xf numFmtId='15'/><xf numFmtId='164'/></cellXfs></s>"),
            ("xl/sharedStrings.xml", $"<sst {x}><si><t>Invoice</t></si></sst>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet {x}><sheetData><row><c t='s'><v>0</v></c><c><v>10432</v></c><c t='str'><f>A1</f><v>Formula text</v></c></row>" +
                "<row><c t='s'><v>0</v></c><c s='1'><v>45356</v></c><c s='2'><v>1960</v></c></row>" +
                "<row><c t='inlineStr'><is><t>red</t></is></c><c t='inlineStr'><is><t>dish</t></is></c></row></sheetData></worksheet>"));
        Finds(2, "Invoice");
        Finds(1, "Invoice 10432");
        Finds(1, "Formula text");
        Finds(1, "5-Mar-24");
        Finds(1, "2024-03-05");
        Finds(1, "March 5, 2024");
        Finds(1, "$1,960.00");
        Finds(1, "1960.00");
        Finds(0, "reddish");
        Assert.Equal("Sheet \"Bills\"", _box.Search("10432").Hits[0].Snippets[0].Location);
    }

    [Theory]
    [InlineData(10432, null, "10432")]
    [InlineData(0.1 + 0.2, null, "0.3")]
    [InlineData(1234567.891, "#,##0.00", "1,234,567.89")]
    [InlineData(-5.5, "0.00", "-5.50")]
    [InlineData(-5.5, "#,##0.00;(#,##0.00)", "(5.50)")]
    [InlineData(0.256, "0.0%", "25.6%")]
    [InlineData(0.25, "0%", "25%")]
    [InlineData(42, "00000", "00042")]
    [InlineData(123456789, "000-00-0000", "123-45-6789")]
    [InlineData(6045551234, "(000) 000-0000", "(604) 555-1234")]
    [InlineData(12.5, "[$€-407]#,##0.00", "€12.50")]
    [InlineData(45356.5, "yyyy/mm/dd hh:mm", "2024/03/05 12:00")]
    [InlineData(45356.75, "d mmmm yyyy h:mm AM/PM", "5 March 2024 6:00 PM")]
    [InlineData(1.5, "[h]:mm", "36:00")]
    [InlineData(59, "yyyy-mm-dd", "1900-02-28")]
    [InlineData(61, "yyyy-mm-dd", "1900-03-01")]
    [InlineData(1.5, "# ?/?", "1.5")]
    [InlineData(1500000, "0.0,,", "1500000")]
    public void Numbers_look_like_they_do_in_excel(double value, string? format, string expected) =>
        Assert.Equal(expected, CellFormat.Render(value, format, false, CultureInfo.GetCultureInfo("en-US")).Display);

    [Fact]
    public void Xls_cells_including_a_string_cut_in_two()
    {
        byte[] Workbook(int sheetAt) => Ole.Join(
            Ole.Biff(0x809, (ushort)0x600, (ushort)5, 0, 0, 0),
            Ole.Biff(0x85, sheetAt, (ushort)0, (byte)4, (byte)0, "Old1"),
            Ole.Biff(0xE0, (ushort)0, (ushort)0, new byte[16]),
            Ole.Biff(0xE0, (ushort)0, (ushort)15, new byte[16]),
            // "Hello world" continues in the next record, switching to 16-bit characters half-way.
            Ole.Biff(0xFC, 1, 1, (ushort)11, (byte)0, "Hello "),
            Ole.Biff(0x3C, (byte)1, Encoding.Unicode.GetBytes("wörld")),
            Ole.Biff(0x0A),
            Ole.Biff(0x809, (ushort)0x600, (ushort)16, 0, 0, 0),
            Ole.Biff(0xFD, (ushort)0, (ushort)0, (ushort)0, 0),
            Ole.Biff(0x203, (ushort)0, (ushort)1, (ushort)0, 10432.0),
            Ole.Biff(0x27E, (ushort)1, (ushort)0, (ushort)1, 45356 << 2 | 2),
            Ole.Biff(0x06, (ushort)1, (ushort)1, (ushort)0, (byte)0, new byte[5], (ushort)0xFFFF, new byte[8]),
            Ole.Biff(0x207, (ushort)6, (byte)0, "result"),
            Ole.Biff(0x0A));
        byte[] draft = Workbook(0);
        int second = draft.AsSpan().LastIndexOf(new byte[] { 0x09, 0x08 });
        _box.Bytes("a.xls", Ole.Build(("Workbook", Workbook(second))));
        Finds(1, "Hello wörld 10432");
        Finds(1, "5-Mar-24 result");
        Finds(1, "2024-03-05");
        Assert.Equal("Sheet \"Old1\"", _box.Search("10432").Hits[0].Snippets[0].Location);
    }

    // ------------------------------------------------------------------ PowerPoint

    [Fact]
    public void Ppt_reads_current_slides_and_not_deleted_ones()
    {
        byte[] oldSlide = Ole.Ppt(0x3EE, true, 0, Ole.Ppt(0xFA8, false, 0, "deletedtext"));
        byte[] slide = Ole.Ppt(0x3EE, true, 0, Ole.Ppt(0x40C, true, 0, Ole.Ppt(0xF00D, false, 0,
            Ole.Ppt(0xFA0, false, 0, Encoding.Unicode.GetBytes("boxed café")))));
        byte[] document = Ole.Ppt(0x3E8, true, 0, Ole.Ppt(0xFF0, true, 0,
            Ole.Ppt(0x3F3, false, 0, 2, new byte[16]), Ole.Ppt(0xFA8, false, 0, "The title")));
        int slideAt = oldSlide.Length, docAt = slideAt + slide.Length, dirAt = docAt + document.Length;
        byte[] directory = Ole.Ppt(0x1772, false, 0, 2 << 20 | 1, docAt, slideAt);
        byte[] edit = Ole.Ppt(0xFF5, false, 0, 0, 0, 0, dirAt, 1, 0, 0);
        _box.Bytes("a.ppt", Ole.Build(
            ("PowerPoint Document", Ole.Join(oldSlide, slide, document, directory, edit)),
            ("Current User", Ole.Ppt(0xFF6, false, 0, 0x14, 0xE391C05Fu, dirAt + directory.Length))));
        Finds(1, "The title");
        Finds(1, "boxed café");
        Finds(0, "deletedtext");
        Assert.Equal("Slide 1", _box.Search("title").Hits[0].Snippets[0].Location);
    }

    [Fact]
    public void Unreadable_old_files_are_reported()
    {
        _box.Bytes("a.ppt", Ole.Build(("PowerPoint Document", new byte[100]))).Bytes("b.xls", [9, 4, 6, 0, 0, 4, 0x10, 0]);
        Assert.Equal(2, _box.Search("anything").Problems.Count);
    }

    // ------------------------------------------------------------------ emails and e-books

    [Fact]
    public void Eml_body_headers_and_attachments()
    {
        _box.Text("a.eml", string.Join("\r\n", "From: Ann <ann@example.org>", "To: bob@example.org", "Subject: =?utf-8?Q?R=C3=A9union?=",
            "MIME-Version: 1.0", "Content-Type: multipart/mixed; boundary=X", "", "--X", "Content-Type: multipart/alternative; boundary=Y", "",
            "--Y", "Content-Type: text/plain; charset=utf-8", "Content-Transfer-Encoding: base64", "", Convert.ToBase64String("Hello café"u8), "",
            "--Y", "Content-Type: text/html", "", "<p>Hello caf&eacute; only<b>in</b>html</p>", "--Y--",
            "--X", "Content-Type: application/pdf; name=bill.pdf", "Content-Disposition: attachment; filename=bill.pdf", "", "x", "--X--", ""));
        Finds(1, "Hello café");
        Finds(1, "onlyinhtml");
        Finds(1, "Réunion");
        Finds(1, "ann@example.org");
        Finds(1, "bill.pdf");
        Assert.Contains("bill.pdf", _box.Search("zzz").Problem);
    }

    [Fact]
    public void Msg_body_and_recipients()
    {
        _box.Bytes("a.msg", Ole.Build(
            ("__properties_version1.0", Ole.Join(new byte[32], 0x3FFD0003u, 0u, 1251, 0)),
            ("__substg1.0_0037001F", Encoding.Unicode.GetBytes("Quarterly café")),
            ("__substg1.0_1000001E", Encoding.Latin1.GetBytes("\xcf\xf0\xe8\xe2\xe5\xf2")),
            ("__recip_version1.0_#00000000/__substg1.0_39FE001F", Encoding.Unicode.GetBytes("bob@example.org")),
            ("__attach_version1.0_#00000000/__substg1.0_3707001F", Encoding.Unicode.GetBytes("plan.docx"))));
        Finds(1, "Quarterly café");
        Finds(1, "Привет");
        Finds(1, "bob@example.org");
        Assert.Contains("plan.docx", _box.Search("zzz").Problem);
    }

    [Fact]
    public void Epub_pages_in_reading_order()
    {
        _box.Zip("a.epub", ("META-INF/container.xml", "<c><rootfile full-path='OPS/book.opf'/></c>"),
            ("OPS/book.opf", "<p><manifest><item id='a' href='text/z.xhtml'/><item id='b' href='text/a%20b.xhtml'/></manifest>" +
                             "<spine><itemref idref='a'/><itemref idref='b'/></spine></p>"),
            ("OPS/text/z.xhtml", "<html><p>It was a <i>dark</i> night</p></html>"), ("OPS/text/a b.xhtml", "<p>The end</p>"));
        Finds(1, "a dark night");
        Assert.Equal("Part 2 of 2", _box.Search("the end").Hits[0].Snippets[0].Location);
    }

    // ------------------------------------------------------------------ PDF

    private static readonly byte[] Pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC");

    /// <summary>Page 1: typed. Page 2: a scan with a footer. Page 3: a line-end hyphen. Page 4: blank.</summary>
    private static byte[] Pdf()
    {
        var b = new PdfDocumentBuilder();
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        b.AddPage(PageSize.A4).AddText("Real typed text on this page, plenty of it for the check", 12, new PdfPoint(50, 700), font);
        var scan = b.AddPage(PageSize.A4);
        scan.AddPng(Pixel, new PdfRectangle(0, 0, 595, 842));
        scan.AddText("Scanned with SuperScanner Pro app 2024", 8, new PdfPoint(50, 20), font);
        var hyphen = b.AddPage(PageSize.A4);
        hyphen.AddText("this line has some infor-", 12, new PdfPoint(50, 700), font);
        hyphen.AddText("mation about a well-", 12, new PdfPoint(50, 685), font);
        hyphen.AddText("known subject", 12, new PdfPoint(50, 670), font);
        b.AddPage(PageSize.A4);
        return b.Build();
    }

    [Fact]
    public void Pdf_scan_with_a_footer_gets_ocr()
    {
        _box.Bytes("a.pdf", Pdf());
        Finds(1, "ocrword p2");
        Finds(0, "ocrword p1");
        Finds(0, "ocrword p3");
        Finds(1, "SuperScanner");
    }

    [Fact]
    public void Pdf_says_which_pages_were_not_read()
    {
        _box.Bytes("a.pdf", Pdf());
        Assert.Contains("page 2 looked scanned", _box.Search("typed", ocr: false).Problem);
        Assert.Equal("", _box.Search("typed").Problem);
        _box.Bytes("ocrfails.pdf", Pdf());
        Assert.Contains("OCR failed on pages 2, 4", _box.Search("typed").Problem);
    }

    [Fact]
    public void Pdf_words_split_at_the_end_of_a_line()
    {
        _box.Bytes("a.pdf", Pdf());
        Finds(1, "some information about");
        Finds(1, "well-known subject");
    }

    // ------------------------------------------------------------------ the rest

    [Fact]
    public void Csv_export_quotes_and_defuses_formulas()
    {
        var hit = new SearchHit(Path.Combine("d", "a.txt"), "TXT", 2, [new Snippet("Page 1", "=1+1, \"x\"")], new DateTime(2024, 3, 5));
        var w = new StringWriter();
        CsvExport.Write(w, [hit], [new SearchProblem(Path.Combine("d", "b.pdf"), "Damaged")], CultureInfo.GetCultureInfo("en-US"));
        var lines = w.ToString().Split("\r\n");
        Assert.Equal("Match,a.txt,d,TXT,2024-03-05 00:00,2,Page 1,\"'=1+1, \"\"x\"\"\"", lines[1]);
        Assert.Equal("Not fully searched,b.pdf,d,PDF,,,,Damaged", lines[2]);
    }

    [Fact]
    public void Settings_survive_a_restart_and_a_damaged_file()
    {
        string path = Path.Combine(_box.Root, "sub", "settings.json");
        new AppSettings { IgnoreAccents = true, Images = false, Folder = "X" }.Save(path);
        var loaded = AppSettings.Load(path);
        Assert.True(loaded.IgnoreAccents && !loaded.Images && loaded.Word && loaded.Folder == "X");
        File.WriteAllText(path, "{oops");
        Assert.True(AppSettings.Load(path).Images);
    }
}
