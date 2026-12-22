namespace DriveTextSearch;

/// <summary>Replaces WindowsOcr.cs, which only compiles for Windows. Every page "reads" as "ocrword p(number)".</summary>
internal static class WindowsOcr
{
    public static bool IsAvailable => true;

    public static Dictionary<int, string> RecognizePdfPages(string path, IReadOnlyList<int> pageNumbers, List<int> failedPages,
        CancellationToken ct, Action<int, int>? progress)
    {
        if (path.Contains("ocrfails")) { failedPages.AddRange(pageNumbers); return []; }
        return pageNumbers.ToDictionary(n => n, n => $"ocrword p{n}");
    }

    public static List<(int Page, string Text)> RecognizeImage(string path, CancellationToken ct, Action<int, int>? progress) =>
        [(1, "ocrword")];
}
