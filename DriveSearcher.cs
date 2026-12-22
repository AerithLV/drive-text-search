using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace DriveTextSearch;

internal sealed record SearchOptions(string Query, bool MatchCase, bool WholeWord, FileCategory Categories, bool UseOcr,
    bool IgnoreAccents = false);

internal sealed record Snippet(string? Location, string Text);

internal sealed record SearchHit(string Path, string TypeLabel, int Matches, IReadOnlyList<Snippet> Snippets, DateTime Modified);

internal sealed record SearchProblem(string Path, string Message);

/// <summary>Walks a drive/folder, extracts text from supported files and reports matches.</summary>
internal sealed class DriveSearcher
{
    private const int MaxSnippetsPerFile = 30;
    private const int ContextChars = 80;

    private readonly SearchOptions _options;
    private readonly TextMatcher _matcher;
    private readonly Action<SearchHit> _onHit;
    private readonly Action<SearchProblem> _onProblem;

    private int _filesFound;
    private int _filesScanned;
    private string _currentFile = "";

    public DriveSearcher(SearchOptions options, Action<SearchHit> onHit, Action<SearchProblem> onProblem)
    {
        _options = options;
        _matcher = new TextMatcher(options);
        _onHit = onHit;
        _onProblem = onProblem;
    }

    public int FilesFound => Volatile.Read(ref _filesFound);
    public int FilesScanned => Volatile.Read(ref _filesScanned);
    public string CurrentFile => Volatile.Read(ref _currentFile);

    public void Run(string root, CancellationToken ct)
    {
        if (_matcher.IsEmpty) return;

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

        // NoBuffering hands files out one at a time, so slow OCR files don't pile up behind one worker.
        Parallel.ForEach(Partitioner.Create(files, EnumerablePartitionerOptions.NoBuffering), parallel,
            path => SearchFile(path, ct));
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
            activity => Volatile.Write(ref _currentFile, $"{name}  ({activity})"),
            note => _onProblem(new SearchProblem(path, note)));

        try
        {
            var segments = TextExtractor.Extract(path, kind, extractOptions, ct);
            int matches = 0;
            var snippets = new List<Snippet>();

            foreach (var segment in segments)
            {
                ct.ThrowIfCancellationRequested();
                int found = FindMatches(segment.Text, segment.Location, snippets);
                // Other ways of writing the same content; only looked at when the main text has no
                // match, so nothing is counted twice.
                for (int i = 0; found == 0 && i < (segment.Variants?.Count ?? 0); i++)
                    found = FindMatches(segment.Variants![i], segment.Location, snippets);
                matches += found;
            }

            if (matches > 0)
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

    private int FindMatches(string rawText, string? location, List<Snippet> snippets)
    {
        string text = TextNormalizer.Normalize(rawText);
        int count = 0;
        foreach (var (start, length) in _matcher.Find(text))
        {
            count++;
            if (snippets.Count < MaxSnippetsPerFile)
                snippets.Add(new Snippet(location, MakeSnippet(text, start, length)));
        }
        return count;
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

/// <summary>Finds the search phrase in normalized text, honouring the case / whole word / accent options.</summary>
internal sealed class TextMatcher
{
    private readonly SearchOptions _options;
    private readonly string _needle;
    private readonly StringComparison _comparison;

    public TextMatcher(SearchOptions options)
    {
        _options = options;
        _needle = TextNormalizer.Normalize(options.Query).Trim();
        if (options.IgnoreAccents) _needle = AccentFolder.Fold(_needle, out _);
        _comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    public bool IsEmpty => _needle.Length == 0;

    /// <summary>Positions refer to <paramref name="normalizedText"/>, even when accents are ignored.</summary>
    public IEnumerable<(int Start, int Length)> Find(string normalizedText)
    {
        if (IsEmpty) yield break;
        int[]? map = null;
        string text = _options.IgnoreAccents ? AccentFolder.Fold(normalizedText, out map) : normalizedText;

        int index = 0;
        while (index <= text.Length - _needle.Length)
        {
            int found = text.IndexOf(_needle, index, _comparison);
            if (found < 0) yield break;

            if (_options.WholeWord && !IsWholeWord(text, found, _needle.Length))
            {
                index = found + 1;
                continue;
            }

            index = found + _needle.Length;
            if (map is null)
            {
                yield return (found, _needle.Length);
            }
            else
            {
                int start = map[found];
                int end = map[index - 1] + 1;
                while (end < normalizedText.Length && AccentFolder.IsMark(normalizedText[end])) end++;
                yield return (start, end - start);
            }
        }
    }

    private static bool IsWholeWord(string text, int start, int length)
    {
        int end = start + length;
        bool startOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]) || !char.IsLetterOrDigit(text[start]);
        bool endOk = end >= text.Length || !char.IsLetterOrDigit(text[end]) || !char.IsLetterOrDigit(text[end - 1]);
        return startOk && endOk;
    }
}

/// <summary>Turns "é" into "e", "ø" into "o" and so on, for Latin, Greek and Cyrillic letters.
/// Other scripts are left alone, because there the marks change the letter itself.</summary>
internal static class AccentFolder
{
    private const int TableSize = 0x2000;
    private static readonly string?[] Table = BuildTable(); // null = keep the character

    public static bool IsMark(char c) => c is >= '\u0300' and <= '\u036F';

    /// <param name="map">For each folded character, its index in <paramref name="text"/>; null if nothing changed.</param>
    public static string Fold(string text, out int[]? map)
    {
        map = null;
        int i = 0;
        while (i < text.Length && (text[i] >= TableSize || Table[text[i]] is null)) i++;
        if (i == text.Length) return text;

        var sb = new StringBuilder(text.Length + 16);
        var positions = new List<int>(text.Length + 16);
        for (i = 0; i < text.Length; i++)
        {
            char c = text[i];
            string? folded = c < TableSize ? Table[c] : null;
            if (folded is null)
            {
                sb.Append(c);
                positions.Add(i);
                continue;
            }
            sb.Append(folded);
            for (int k = 0; k < folded.Length; k++) positions.Add(i);
        }
        map = positions.ToArray();
        return sb.ToString();
    }

    private static string?[] BuildTable()
    {
        var table = new string?[TableSize];
        for (int i = 0xC0; i < TableSize; i++)
        {
            if (i >= 0x590 && i < 0x1E00) continue;
            char c = (char)i;
            if (IsMark(c)) { table[i] = ""; continue; }
            if (!char.IsLetter(c)) continue;
            string plain = string.Concat(c.ToString().Normalize(NormalizationForm.FormD)
                .Where(x => CharUnicodeInfo.GetUnicodeCategory(x) != UnicodeCategory.NonSpacingMark));
            if (plain.Length > 0 && plain != c.ToString()) table[i] = plain;
        }
        // Letters Unicode doesn't treat as "letter + accent".
        foreach (var (from, to) in new[] { ("ø", "o"), ("Ø", "O"), ("ł", "l"), ("Ł", "L"), ("đ", "d"), ("Đ", "D"),
                     ("ı", "i"), ("ß", "ss"), ("æ", "ae"), ("Æ", "AE"), ("œ", "oe"), ("Œ", "OE") })
            table[from[0]] = to;
        return table;
    }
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
