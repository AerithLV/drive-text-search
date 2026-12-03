namespace DriveTextSearch;

internal enum FileKind
{
    None,
    PlainText,
    Pdf,
    WordOpenXml,      // .docx .docm .dotx .dotm
    WordBinary,       // .doc .dot (Word 97-2003)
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
            [".xml"] = (FileKind.PlainText, FileCategory.Text),
            [".htm"] = (FileKind.PlainText, FileCategory.Text),
            [".html"] = (FileKind.PlainText, FileCategory.Text),
            [".nfo"] = (FileKind.PlainText, FileCategory.Text),
            [".srt"] = (FileKind.PlainText, FileCategory.Text),

            // Other Office files
            [".xlsx"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".xlsm"] = (FileKind.ExcelOpenXml, FileCategory.OtherOffice),
            [".pptx"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".pptm"] = (FileKind.PowerPointOpenXml, FileCategory.OtherOffice),
            [".ods"] = (FileKind.OpenDocument, FileCategory.OtherOffice),
            [".odp"] = (FileKind.OpenDocument, FileCategory.OtherOffice),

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
