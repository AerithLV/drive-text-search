using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace DriveTextSearch;

/// <summary>
/// OCR using what's built into Windows 10/11: Windows.Data.Pdf renders PDF pages, Windows.Graphics.Imaging
/// decodes image files, and Windows.Media.Ocr reads the text. Uses the OCR languages that come with the
/// user's installed Windows display languages.
/// </summary>
internal static class WindowsOcr
{
    private const double PdfRenderDpi = 300;

    /// <summary>Images smaller than this (icons, thumbnails, bullets) aren't worth OCR'ing.</summary>
    private const int MinImageSide = 64;
    private const int MinImageLongSide = 200;

    private static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            return OcrEngine.TryCreateFromUserProfileLanguages() is not null;
        }
        catch (Exception)
        {
            return false;
        }
    });

    /// <summary>True if Windows has at least one OCR-capable language installed.</summary>
    public static bool IsAvailable => Available.Value;

    // ------------------------------------------------------------------ PDF pages

    /// <summary>OCRs the given 1-based PDF page numbers. Returns page number → recognised text.
    /// Pages that can't be rendered or read are added to <paramref name="failedPages"/>.</summary>
    public static Dictionary<int, string> RecognizePdfPages(
        string path, IReadOnlyList<int> pageNumbers, List<int> failedPages, CancellationToken ct, Action<int, int>? progress)
    {
        var engine = CreateEngine();
        var file = StorageFile.GetFileFromPathAsync(path).AsTask(ct).GetAwaiter().GetResult();
        var document = global::Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file).AsTask(ct).GetAwaiter().GetResult();

        var result = new Dictionary<int, string>();
        int done = 0;
        foreach (int number in pageNumbers)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(++done, pageNumbers.Count);
            if (number < 1 || number > document.PageCount)
            {
                failedPages.Add(number);
                continue;
            }

            try
            {
                using var page = document.GetPage((uint)(number - 1));
                result[number] = RecognizePdfPage(engine, page, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                failedPages.Add(number); // one bad page shouldn't lose the others
            }
        }
        return result;
    }

    private static string RecognizePdfPage(OcrEngine engine, PdfPage page, CancellationToken ct)
    {
        // page.Size is in DIPs (1/96 inch). Render at ~300 DPI, but within the OCR engine's size limit.
        double scale = PdfRenderDpi / 96.0;
        double width = Math.Max(1, page.Size.Width * scale);
        double height = Math.Max(1, page.Size.Height * scale);
        double fit = FitFactor(width, height);

        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Floor(width * fit)),
            DestinationHeight = (uint)Math.Max(1, Math.Floor(height * fit)),
            BackgroundColor = new global::Windows.UI.Color { A = 255, R = 255, G = 255, B = 255 },
        };

        using var stream = new InMemoryRandomAccessStream();
        page.RenderToStreamAsync(stream, options).AsTask(ct).GetAwaiter().GetResult();

        var decoder = BitmapDecoder.CreateAsync(stream).AsTask(ct).GetAwaiter().GetResult();
        using var bitmap = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
            .AsTask(ct).GetAwaiter().GetResult();
        return Recognize(engine, bitmap, ct);
    }

    // ------------------------------------------------------------------ image files

    /// <summary>
    /// OCRs an image file (JPEG, PNG, TIFF, BMP …). Multi-page TIFFs return one entry per page.
    /// Returns (1-based page/frame number, text); tiny images are skipped and return nothing.
    /// </summary>
    public static List<(int Page, string Text)> RecognizeImage(string path, CancellationToken ct, Action<int, int>? progress)
    {
        var engine = CreateEngine();
        var result = new List<(int, string)>();

        var file = StorageFile.GetFileFromPathAsync(path).AsTask(ct).GetAwaiter().GetResult();
        using var stream = file.OpenAsync(FileAccessMode.Read).AsTask(ct).GetAwaiter().GetResult();

        BitmapDecoder decoder;
        try
        {
            decoder = BitmapDecoder.CreateAsync(stream).AsTask(ct).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new UnsupportedContentException("Image couldn't be opened (damaged, or a format Windows can't decode).");
        }

        uint frames = decoder.FrameCount;
        for (uint i = 0; i < frames; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (frames > 1) progress?.Invoke((int)i + 1, (int)frames);

            var frame = decoder.GetFrameAsync(i).AsTask(ct).GetAwaiter().GetResult();
            uint w = frame.OrientedPixelWidth, h = frame.OrientedPixelHeight;
            if (Math.Min(w, h) < MinImageSide || Math.Max(w, h) < MinImageLongSide)
                continue;

            // Shrink only if bigger than the OCR engine accepts; uniform scale keeps the aspect ratio.
            double fit = FitFactor(w, h);
            var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
            if (fit < 1.0)
            {
                transform.ScaledWidth = (uint)Math.Max(1, Math.Floor(frame.PixelWidth * fit));
                transform.ScaledHeight = (uint)Math.Max(1, Math.Floor(frame.PixelHeight * fit));
            }

            using var bitmap = frame.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation, // phone photos taken sideways
                    ColorManagementMode.DoNotColorManage)
                .AsTask(ct).GetAwaiter().GetResult();

            result.Add(((int)i + 1, Recognize(engine, bitmap, ct)));
        }
        return result;
    }

    // ------------------------------------------------------------------ shared

    private static OcrEngine CreateEngine() =>
        OcrEngine.TryCreateFromUserProfileLanguages()
        ?? throw new UnsupportedContentException("Windows OCR isn't available (no OCR language installed).");

    private static string Recognize(OcrEngine engine, SoftwareBitmap bitmap, CancellationToken ct)
    {
        var ocr = engine.RecognizeAsync(bitmap).AsTask(ct).GetAwaiter().GetResult();
        return string.Join("\n", ocr.Lines.Select(line => line.Text));
    }

    /// <summary>Scale factor (≤ 1) that fits an image inside the OCR engine's maximum dimension.</summary>
    private static double FitFactor(double width, double height)
    {
        double max = OcrEngine.MaxImageDimension;
        return Math.Min(1.0, Math.Min(max / width, max / height));
    }
}
