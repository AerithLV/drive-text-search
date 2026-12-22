namespace DriveTextSearch;

internal enum FileKind
{
    None,
    PlainText,
    Pdf,
    WordOpenXml,      // .docx .docm .dotx .dotm
    WordBinary,       // .doc .dot (Word 97-2003)
    ExcelBinary,      // .xls .xlt (Excel 5.0-2003)
    PowerPointBinary, // .ppt .pps .pot (PowerPoint 97-2003)
    OutlookMessage,   // .msg
    Ole,              // any of the four above, once the file signature has been checked
    Email,            // .eml
    Epub,
    Html,
    Xml,
    Rtf,
    OpenDocument,     // .odt .ods .odp
    ExcelOpenXml,     // .xlsx .xlsm
    PowerPointOpenXml, // .pptx .pptm
    Image,            // .jpg .png .tif … (searched with OCR)
}

[Flags]
internal enum FileCategory
{
    None = 0,
    Word = 1,
    Pdf = 2,
    Text = 4,
    OtherOffice = 8,
    Images = 16,
    MailAndBooks = 32,
}

internal static class FileTypes
{
    private static readonly Dictionary<string, (FileKind Kind, FileCategory Category)> Map =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Word-style documents
            [".doc"] = (FileKind.WordBinary, FileCategory.Word),
            [".dot"] = (FileKind.WordBinary, FileCategory.Word),
            [".docx"] = (FileKind.WordOpenXml, FileCategory.Word),
            [".docm"] = (FileKind.WordOpenXml, FileCategory.Word),
            [".dotx"] = (FileKind.WordOpenXml, FileCategory.Word),
            [".dotm"] = (FileKind.WordOpenXml, FileCategory.Word),
            [".rtf"] = (FileKind.Rtf, FileCategory.Word),
            [".odt"] = (FileKind.OpenDocument, FileCategory.Word),
            [".ott"] = (FileKind.OpenDocument, FileCategory.Word),

            // PDF
            [".pdf"] = (FileKind.Pdf, FileCategory.Pdf),

            // Plain text variants
            [".txt"] = (FileKind.PlainText, FileCategory.Text),
            [".text"] = (FileKind.PlainText, FileCategory.Text),
            [".log"] = (FileKind.PlainText, FileCategory.Text),
            [".md"] = (FileKind.PlainText, FileCategory.Text),
            [".markdown"] = (FileKind.PlainText, FileCategory.Text),
            [".csv"] = (FileKind.PlainText, FileCategory.Text),
            [".tsv"] = (FileKind.PlainText, FileCategory.Text),
            [".ini"] = (FileKind.PlainText, FileCategory.Text),
            [".cfg"] = (FileKind.PlainText, FileCategory.Text),
            [".conf"] = (FileKind.PlainText, FileCategory.Text),
            [".json"] = (FileKind.PlainText, FileCategory.Text),
            [".xml"] = (FileKind.Xml, FileCategory.Text),
            [".htm"] = (FileKind.Html, FileCategory.Text),
            [".xhtml"] = (FileKind.Html, FileCategory.Text),
            [".html"] = (FileKind.Html, FileCategory.Text),
            [".nfo"] = (FileKind.PlainText, FileCategory.Text),
            [".srt"] = (FileKind.PlainText, FileCategory.Text),

            // Other Office files
            [".xls"] = (FileKind.ExcelBinary, FileCategory.OtherOffice),
            [".xlt"] = (FileKind.ExcelBinary, FileCategory.OtherOffice),
            [".ppt"] = (FileKind.PowerPointBinary, FileCategory.OtherOffice),
            [".pps"] = (FileKind.PowerPointBinary, FileCategory.OtherOffice),
            [".pot"] = (FileKind.PowerPointBinary, FileCategory.OtherOffice),
            [".xltx"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".xltm"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".ppsx"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".ppsm"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".potx"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".xlsx"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".xlsm"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".pptx"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".pptm"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".ods"] = (FileKind.OpenDocument, FileCategory.OtherOffice),
            [".odp"] = (FileKind.OpenDocument, FileCategory.OtherOffice),

            // Emails and e-books
            [".eml"] = (FileKind.Email, FileCategory.MailAndBooks),
            [".msg"] = (FileKind.OutlookMessage, FileCategory.MailAndBooks),
            [".epub"] = (FileKind.Epub, FileCategory.MailAndBooks),

            // Images: scans / photos of documents, read with OCR
            [".jpg"] = (FileKind.Image, FileCategory.Images),
            [".jpeg"] = (FileKind.Image, FileCategory.Images),
            [".jpe"] = (FileKind.Image, FileCategory.Images),
            [".jfif"] = (FileKind.Image, FileCategory.Images),
            [".png"] = (FileKind.Image, FileCategory.Images),
            [".tif"] = (FileKind.Image, FileCategory.Images),
            [".tiff"] = (FileKind.Image, FileCategory.Images),
            [".bmp"] = (FileKind.Image, FileCategory.Images),
        };

    public static (FileKind Kind, FileCategory Category) Classify(string path) =>
        Map.TryGetValue(Path.GetExtension(path), out var v) ? v : (FileKind.None, FileCategory.None);
}
