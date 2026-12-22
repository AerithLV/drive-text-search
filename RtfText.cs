using System.Text;

namespace DriveTextSearch;

/// <summary>Minimal RTF → plain text converter (good enough for searching).</summary>
internal static class RtfText
{
    // Groups whose contents are never document text.
    private static readonly HashSet<string> SkipDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "objdata", "themedata",
        "colorschememapping", "latentstyles", "datastore", "xmlnstbl", "listtable", "listoverridetable",
        "rsidtbl", "generator", "filetbl", "revtbl", "fldinst", "mmathPr", "pgdsctbl", "shppict",
        "nonshppict", "sp", "shprslt", "userprops", "xform", "wgrffmtfilter", "panose", "falt", "fontemb",
        "fontfile", "bkmkstart", "bkmkend", "template", "operator", "author", "title", "subject",
    };

    // Written as "\*\shpinst", which normally means "skip me", but these hold the text of text boxes.
    // (Their fallback copy, \shprslt, is in the list above so the text isn't counted twice.)
    private static readonly HashSet<string> TextBoxDestinations = new(StringComparer.Ordinal) { "shpinst", "do" };

    public static string ToPlainText(string rtf)
    {
        var sb = new StringBuilder(rtf.Length / 2);
        var stack = new Stack<(bool Skip, int Uc)>();
        bool skip = false;
        bool starred = false; // just saw \* in a group that wasn't being skipped
        int uc = 1;          // number of fallback chars that follow a \uN
        int skipChars = 0;   // fallback chars still to swallow
        Encoding codePage = Encoding.GetEncoding(1252);
        var pending = new List<byte>(); // consecutive \'hh bytes (decoded together for multi-byte code pages)

        void FlushBytes()
        {
            if (pending.Count == 0) return;
            sb.Append(codePage.GetString(pending.ToArray()));
            pending.Clear();
        }

        void Emit(char ch)
        {
            if (skip) return;
            if (skipChars > 0) { skipChars--; return; }
            sb.Append(ch);
        }

        int i = 0, n = rtf.Length;
        while (i < n)
        {
            char c = rtf[i];
            if (!(c == '\\' && i + 1 < n && rtf[i + 1] == '\''))
                FlushBytes();

            switch (c)
            {
                case '{':
                    stack.Push((skip, uc));
                    skipChars = 0;
                    i++;
                    continue;
                case '}':
                    if (stack.Count > 0) (skip, uc) = stack.Pop();
                    skipChars = 0;
                    i++;
                    continue;
                case '\r':
                case '\n':
                    i++;
                    continue;
                case '\\':
                    break;
                default:
                    Emit(c);
                    i++;
                    continue;
            }

            // Control sequence
            i++;
            if (i >= n) break;
            char d = rtf[i];

            if (d == '\'')
            {
                if (i + 2 < n && TryHex(rtf[i + 1], rtf[i + 2], out byte b))
                {
                    if (!skip)
                    {
                        if (skipChars > 0) skipChars--;
                        else pending.Add(b);
                    }
                    i += 3;
                }
                else
                {
                    i++;
                }
                continue;
            }

            if (!char.IsAsciiLetter(d))
            {
                i++;
                switch (d)
                {
                    case '\\' or '{' or '}': Emit(d); break;
                    case '~': Emit(' '); break;
                    case '_': Emit('-'); break;
                    case '*': starred = !skip; skip = true; break; // ignorable destination
                    case '\r' or '\n': Emit('\n'); break;
                }
                continue;
            }

            int wordStart = i;
            while (i < n && char.IsAsciiLetter(rtf[i])) i++;
            string word = rtf.Substring(wordStart, i - wordStart);

            int? param = null;
            bool negative = false;
            if (i < n && rtf[i] == '-') { negative = true; i++; }
            int numStart = i;
            while (i < n && char.IsAsciiDigit(rtf[i])) i++;
            if (i > numStart && long.TryParse(rtf.AsSpan(numStart, Math.Min(i - numStart, 10)), out long v))
                param = (int)Math.Clamp(negative ? -v : v, int.MinValue, int.MaxValue);
            if (i < n && rtf[i] == ' ') i++; // delimiter space belongs to the control word

            if (starred && TextBoxDestinations.Contains(word)) skip = false;
            starred = false;

            switch (word)
            {
                case "par" or "line" or "sect" or "page" or "row":
                    Emit('\n');
                    break;
                case "tab" or "cell":
                    Emit('\t');
                    break;
                case "emdash": Emit('—'); break;
                case "endash": Emit('–'); break;
                case "lquote": Emit('‘'); break;
                case "rquote": Emit('’'); break;
                case "ldblquote": Emit('“'); break;
                case "rdblquote": Emit('”'); break;
                case "bullet": Emit('•'); break;
                case "emspace" or "enspace" or "qmspace": Emit(' '); break;
                case "uc":
                    uc = Math.Max(0, param ?? 1);
                    break;
                case "u":
                    if (param is int code && !skip)
                    {
                        Emit((char)(code < 0 ? code + 65536 : code));
                        skipChars = uc;
                    }
                    break;
                case "ansicpg":
                    try { codePage = Encoding.GetEncoding(param ?? 1252); }
                    catch (Exception) { /* keep previous code page */ }
                    break;
                case "bin":
                    if (param > 0) i = (int)Math.Min(n, (long)i + param.Value);
                    break;
                default:
                    if (SkipDestinations.Contains(word)) skip = true;
                    break;
            }
        }

        FlushBytes();
        return sb.ToString();
    }

    private static bool TryHex(char hi, char lo, out byte value)
    {
        int h = HexVal(hi), l = HexVal(lo);
        value = (byte)((h << 4) | l);
        return h >= 0 && l >= 0;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
