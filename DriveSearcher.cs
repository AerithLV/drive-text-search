using System.Text;

namespace DriveTextSearch;

internal sealed record SearchOptions(string Query, bool MatchCase, bool WholeWord, FileCategory Categories, bool UseOcr);

internal sealed record Snippet(string? Location, string Text);

internal sealed record SearchHit(string Path, string TypeLabel, int Matches, IReadOnlyList<Snippet> Snippets, DateTime Modified);

internal sealed record SearchProblem(string Path, string Message);

/// <summary>Walks a drive/folder, extracts text from supported files and reports matches.</summary>
internal sealed class DriveSearcher
{
    private const int MaxSnippetsPerFile = 30;
    private const int ContextChars = 80;

    private readonly SearchOptions _options;
    private readonly string _needle;
    private readonly StringComparison _comparison;
    private readonly Action<SearchHit> _onHit;
    private readonly Action<SearchProblem> _onProblem;

    private int _filesFound;
    private int _filesScanned;
    private string _currentFile = "";

    public DriveSearcher(SearchOptions options, Action<SearchHit> onHit, Action<SearchProblem> onProblem)
    {
        _options = options;
        _needle = TextNormalizer.Normalize(options.Query).Trim();
        _comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        _onHit = onHit;
        _onProblem = onProblem;
    }

    public int FilesFound => Volatile.Read(ref _filesFound);
    public int FilesScanned => Volatile.Read(ref _filesScanned);
    public string CurrentFile => Volatile.Read(ref _currentFile);

    public void Run(string root, CancellationToken ct)
    {
        if (_needle.Length == 0) return;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Skips "System Volume Information", $RECYCLE.BIN, junction loops and cloud-only placeholders.
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Offline,
        };

        var files = Directory.EnumerateFiles(root, "*", enumOptions).Where(IsCandidate);

        var parallel = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
        };

        Parallel.ForEach(files, parallel, path => SearchFile(path, ct));
    }

    private bool IsCandidate(string path)
    {
        var (kind, category) = FileTypes.Classify(path);
        if (kind == FileKind.None || (category & _options.Categories) == 0)
            return false;

        string name = Path.GetFileName(path);
        if (name.StartsWith("~$", StringComparison.Ordinal) ||   // Office lock files
            name.StartsWith("._", StringComparison.Ordinal))     // macOS metadata files on USB sticks
            return false;

        Interlocked.Increment(ref _filesFound);
        return true;
    }

    private void SearchFile(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string name = Path.GetFileName(path);
        Volatile.Write(ref _currentFile, name);
        var (kind, _) = FileTypes.Classify(path);
        var extractOptions = new ExtractOptions(
            _options.UseOcr,
            activity => Volatile.Write(ref _currentFile, $"{name}  ({activity})"));

        try
        {
            var segments = TextExtractor.Extract(path, kind, extractOptions, ct);
            int matches = 0;
            bool anyText = false;
            var snippets = new List<Snippet>();

            foreach (var segment in segments)
            {
                ct.ThrowIfCancellationRequested();
                string text = TextNormalizer.Normalize(segment.Text);
                if (!anyText && !string.IsNullOrWhiteSpace(text)) anyText = true;
                matches += FindMatches(text, segment.Location, snippets);
            }

            if (kind == FileKind.Pdf && !anyText)
            {
                string reason = !_options.UseOcr
                    ? "Scanned image PDF (no text inside). Tick \"Read scanned PDFs (OCR)\" to search it."
                    : !WindowsOcr.IsAvailable
                        ? "Scanned image PDF, but Windows OCR isn't available. Add a language with OCR in Settings › Time & language › Language & region."
                        : "Scanned image PDF, but OCR couldn't read any text from it.";
                _onProblem(new SearchProblem(path, reason));
            }
            else if (matches > 0)
            {
                DateTime modified;
                try { modified = File.GetLastWriteTime(path); }
                catch (Exception) { modified = DateTime.MinValue; }

                string label = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                _onHit(new SearchHit(path, label, matches, snippets, modified));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _onProblem(new SearchProblem(path, Describe(ex)));
        }
        finally
        {
            Interlocked.Increment(ref _filesScanned);
        }
    }

    private int FindMatches(string text, string? location, List<Snippet> snippets)
    {
        int count = 0;
        int index = 0;
        while (index <= text.Length - _needle.Length)
        {
            int found = text.IndexOf(_needle, index, _comparison);
            if (found < 0) break;

            if (_options.WholeWord && !IsWholeWord(text, found, _needle.Length))
            {
                index = found + 1;
                continue;
            }

            count++;
            if (snippets.Count < MaxSnippetsPerFile)
                snippets.Add(new Snippet(location, MakeSnippet(text, found, _needle.Length)));
            index = found + _needle.Length;
        }
        return count;
    }

    private static bool IsWholeWord(string text, int start, int length)
    {
        int end = start + length;
        bool startOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]) || !char.IsLetterOrDigit(text[start]);
        bool endOk = end >= text.Length || !char.IsLetterOrDigit(text[end]) || !char.IsLetterOrDigit(text[end - 1]);
        return startOk && endOk;
    }

    private static string MakeSnippet(string text, int start, int length)
    {
        int matchEnd = start + length;
        int s = Math.Max(0, start - ContextChars);
        int e = Math.Min(text.Length, matchEnd + ContextChars);

        // Avoid starting/ending in the middle of a word where possible.
        if (s > 0)
        {
            int space = text.IndexOf(' ', s, Math.Min(15, start - s));
            if (space >= 0) s = space + 1;
        }
        if (e < text.Length)
        {
            int space = text.LastIndexOf(' ', e - 1, Math.Min(15, e - matchEnd));
            if (space > matchEnd) e = space;
        }

        return (s > 0 ? "…" : "") + text[s..e].Trim() + (e < text.Length ? "…" : "");
    }

    private static string Describe(Exception ex) => ex switch
    {
        UnsupportedContentException => ex.Message,
        UnauthorizedAccessException => "Access denied.",
        FileNotFoundException or DirectoryNotFoundException => "File disappeared (drive removed?).",
        IOException => "Couldn't read the file: " + ex.Message,
        _ when ex.GetType().Name.Contains("Encrypted", StringComparison.OrdinalIgnoreCase) => "Password-protected file.",
        _ => "Couldn't read the file (damaged or unsupported): " + ex.Message,
    };
}

/// <summary>Makes text and the search phrase comparable: collapses whitespace/line breaks,
/// straightens curly quotes and dashes, and expands ligatures (common in PDFs).</summary>
internal static class TextNormalizer
{
    public static string Normalize(string input)
    {
        string s = input;
        try
        {
            s = s.Normalize(NormalizationForm.FormKC); // "ﬁ" → "fi", full-width → normal, etc.
        }
        catch (ArgumentException)
        {
            // invalid surrogate pairs – use the text as-is
        }

        var sb = new StringBuilder(s.Length);
        bool lastWasSpace = false;
        foreach (char c0 in s)
        {
            char c = c0 switch
            {
                '‘' or '’' or '‚' or '‛' or '′' => '\'',
                '“' or '”' or '„' or '″' => '"',
                '‐' or '‑' or '‒' or '–' or '—' or '−' => '-',
                _ => c0,
            };

            if (c is '­' or '​' or '﻿') continue; // soft hyphen, zero-width chars

            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString();
    }
}
