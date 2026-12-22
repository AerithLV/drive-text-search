using System.Net;
using System.Text;

namespace DriveTextSearch;

/// <summary>Turns HTML (or XML) into the text a reader would see.</summary>
internal static class HtmlText
{
    // Tags that don't break a word or a sentence: "is <b>very</b> good" → "is very good".
    private static readonly HashSet<string> InlineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "acronym", "b", "bdi", "bdo", "big", "cite", "code", "del", "dfn", "em", "font", "i", "ins",
        "kbd", "label", "mark", "nobr", "q", "s", "samp", "small", "span", "strike", "strong", "sub", "sup", "tt",
        "u", "var", "wbr", "o:p",
    };

    // Attributes worth searching when the visible text has no match (links, picture descriptions, …).
    private static readonly HashSet<string> SearchedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "alt", "title", "content", "value", "placeholder",
    };

    public static TextSegment ToSegment(string? location, string html)
    {
        string text = ToPlainText(html, isXml: false, out string attributes);
        return new TextSegment(location, text, attributes.Length > 0 ? [attributes] : null);
    }

    public static string ToPlainText(string markup, bool isXml, out string attributes)
    {
        var text = new StringBuilder(markup.Length / 2);
        var attrs = new StringBuilder();
        int i = 0, n = markup.Length;

        while (i < n)
        {
            int lt = markup.IndexOf('<', i);
            if (lt < 0) lt = n;
            if (lt > i) text.Append(WebUtility.HtmlDecode(markup[i..lt]));
            if (lt >= n) break;

            i = lt;
            if (At(markup, i, "<!--"))
            {
                i = After(markup, "-->", i + 4);
                continue;
            }
            if (At(markup, i, "<![CDATA["))
            {
                int close = markup.IndexOf("]]>", i, StringComparison.Ordinal);
                if (close < 0) close = n;
                text.Append(markup, i + 9, close - (i + 9));
                i = Math.Min(n, close + 3);
                continue;
            }

            char next = i + 1 < n ? markup[i + 1] : ' ';
            if (next is '!' or '?')
            {
                i = After(markup, ">", i);
                continue;
            }
            bool closing = next == '/';
            int nameStart = closing ? i + 2 : i + 1;
            if (nameStart >= n || !(char.IsLetter(markup[nameStart]) || markup[nameStart] == '_'))
            {
                text.Append('<'); // a plain "<", as in "3 < 5"
                i++;
                continue;
            }

            int p = nameStart;
            while (p < n && !char.IsWhiteSpace(markup[p]) && markup[p] is not ('>' or '/')) p++;
            string name = markup[nameStart..p];
            p = ReadAttributes(markup, p, attrs);

            if (isXml || !InlineTags.Contains(name)) text.Append('\n');

            if (!isXml && !closing && (name.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                                       name.Equals("style", StringComparison.OrdinalIgnoreCase)))
            {
                int end = markup.IndexOf("</" + name, p, StringComparison.OrdinalIgnoreCase);
                p = end < 0 ? n : end;
            }
            i = p;
        }

        attributes = attrs.ToString();
        return text.ToString();
    }

    /// <summary>Reads up to and including the closing "&gt;" and returns the position after it.</summary>
    private static int ReadAttributes(string s, int p, StringBuilder attrs)
    {
        while (p < s.Length && s[p] != '>')
        {
            if (char.IsWhiteSpace(s[p]) || s[p] is '/' or '=') { p++; continue; }

            int start = p;
            while (p < s.Length && !char.IsWhiteSpace(s[p]) && s[p] is not ('=' or '>' or '/')) p++;
            string name = s[start..p];
            int q = p;
            while (q < s.Length && char.IsWhiteSpace(s[q])) q++;
            if (q >= s.Length || s[q] != '=') continue;

            q++;
            while (q < s.Length && char.IsWhiteSpace(s[q])) q++;
            string value;
            if (q < s.Length && s[q] is '"' or '\'')
            {
                int end = s.IndexOf(s[q], q + 1);
                if (end < 0) end = s.Length;
                value = s[(q + 1)..end];
                p = Math.Min(s.Length, end + 1);
            }
            else
            {
                p = q;
                while (p < s.Length && !char.IsWhiteSpace(s[p]) && s[p] != '>') p++;
                value = s[q..p];
            }
            if (SearchedAttributes.Contains(name) && value.Length > 0 &&
                !value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
                !value.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                attrs.Append(WebUtility.HtmlDecode(value)).Append('\n');
        }
        return Math.Min(s.Length, p + 1);
    }

    private static bool At(string s, int i, string what) => string.CompareOrdinal(s, i, what, 0, what.Length) == 0;

    private static int After(string s, string what, int from)
    {
        int i = from >= s.Length ? -1 : s.IndexOf(what, from, StringComparison.Ordinal);
        return i < 0 ? s.Length : i + what.Length;
    }
}
