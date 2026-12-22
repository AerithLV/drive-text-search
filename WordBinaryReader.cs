using System.Text;

namespace DriveTextSearch;

/// <summary>
/// Extracts text from legacy Word 97-2003 (.doc) files by reading the OLE compound file,
/// the FIB and the piece table. Falls back to a printable-string scan for very old/odd files.
/// </summary>
internal static class WordBinaryReader
{
    public static string ExtractText(CompoundFile cf)
    {
        byte[] wordStream = cf.ReadRootStream("WordDocument")
            ?? throw new UnsupportedContentException("Not a Word document (no WordDocument stream).");

        try
        {
            return ExtractFromPieceTable(cf, wordStream);
        }
        catch (UnsupportedContentException)
        {
            throw;
        }
        catch (Exception)
        {
            // Word 6/95 or a slightly broken file: best-effort scan of the text stream.
            return ExtractPrintableRuns(wordStream);
        }
    }

    private static string ExtractFromPieceTable(CompoundFile cf, byte[] wd)
    {
        if (wd.Length < 0x200) throw new InvalidDataException("FIB too small.");

        ushort wIdent = BitConverter.ToUInt16(wd, 0);
        ushort nFib = BitConverter.ToUInt16(wd, 2);
        ushort flags = BitConverter.ToUInt16(wd, 0x0A);
        if (wIdent is 0xA5EC or 0xA5DC && (flags & 0x0100) != 0)
            throw new UnsupportedContentException("Password-protected document.");
        if (wIdent == 0xA5DC && nFib < 0xC0 && (flags & 0x0004) == 0)
        {
            // Word 6/95, not "fast saved": the text is one block of 8-bit characters.
            uint from = BitConverter.ToUInt32(wd, 0x18), to = BitConverter.ToUInt32(wd, 0x1C);
            if (from < to && to <= wd.Length)
                return CleanWordText(Encoding.GetEncoding(1252).GetString(wd, (int)from, (int)(to - from)));
        }
        if (wIdent != 0xA5EC || nFib < 0xC0) throw new InvalidDataException("Pre-Word 97 format.");

        byte[] table = cf.ReadRootStream((flags & 0x0200) != 0 ? "1Table" : "0Table")
            ?? throw new InvalidDataException("Missing table stream.");

        // Walk the variable-length FIB to reach FibRgFcLcb97.fcClx / lcbClx (pair #33).
        int pos = 32;
        int csw = BitConverter.ToUInt16(wd, pos); pos += 2 + csw * 2;
        int cslw = BitConverter.ToUInt16(wd, pos); pos += 2 + cslw * 4;
        int cbRgFcLcb = BitConverter.ToUInt16(wd, pos); pos += 2;
        if (cbRgFcLcb <= 33) throw new InvalidDataException("FIB too short.");

        int clxField = pos + 33 * 8;
        uint fcClx = BitConverter.ToUInt32(wd, clxField);
        uint lcbClx = BitConverter.ToUInt32(wd, clxField + 4);
        if (lcbClx == 0 || (long)fcClx + lcbClx > table.Length) throw new InvalidDataException("Bad CLX.");

        int p = (int)fcClx;
        int end = p + (int)lcbClx;

        // Skip Prc entries (formatting), find the Pcdt (piece table).
        while (p < end && table[p] == 0x01)
        {
            int cb = BitConverter.ToInt16(table, p + 1);
            if (cb < 0) throw new InvalidDataException("Bad Prc.");
            p += 3 + cb;
        }
        if (p >= end || table[p] != 0x02) throw new InvalidDataException("Missing piece table.");

        int lcb = BitConverter.ToInt32(table, p + 1);
        p += 5;
        if (lcb < 4 || (long)p + lcb > table.Length) throw new InvalidDataException("Bad piece table.");

        int pieces = (lcb - 4) / 12;
        var cp1252 = Encoding.GetEncoding(1252);
        var raw = new StringBuilder();

        for (int i = 0; i < pieces; i++)
        {
            int cpStart = BitConverter.ToInt32(table, p + i * 4);
            int cpEnd = BitConverter.ToInt32(table, p + (i + 1) * 4);
            int count = cpEnd - cpStart;
            if (count <= 0) continue;

            int pcd = p + (pieces + 1) * 4 + i * 8;
            uint fcRaw = BitConverter.ToUInt32(table, pcd + 2);
            bool compressed = (fcRaw & 0x40000000) != 0;
            long fc = fcRaw & 0x3FFFFFFF;

            if (compressed)
            {
                long start = fc / 2;
                if (start >= wd.Length) continue;
                int len = (int)Math.Min(count, wd.Length - start);
                raw.Append(cp1252.GetString(wd, (int)start, len));
            }
            else
            {
                if (fc >= wd.Length) continue;
                int len = (int)Math.Min((long)count * 2, wd.Length - fc) & ~1;
                raw.Append(Encoding.Unicode.GetString(wd, (int)fc, len));
            }
        }

        return CleanWordText(raw.ToString());
    }

    /// <summary>Turns Word's special characters into plain text and drops field codes
    /// (keeps the displayed field result).</summary>
    private static string CleanWordText(string s)
    {
        var sb = new StringBuilder(s.Length);
        var fields = new Stack<bool>(); // true while inside a field's code part
        int codeDepth = 0;

        foreach (char ch in s)
        {
            switch (ch)
            {
                case '\x13': // field begin
                    fields.Push(true);
                    codeDepth++;
                    continue;
                case '\x14': // field separator
                    if (fields.Count > 0 && fields.Peek())
                    {
                        fields.Pop();
                        fields.Push(false);
                        codeDepth--;
                    }
                    continue;
                case '\x15': // field end
                    if (fields.Count > 0 && fields.Pop()) codeDepth--;
                    continue;
            }

            if (codeDepth > 0) continue;

            switch (ch)
            {
                case '\r' or '\x0B' or '\x0C': sb.Append('\n'); break;
                case '\x07' or '\t': sb.Append('\t'); break;
                case '\x1E': sb.Append('-'); break; // non-breaking hyphen
                case '\x1F': break;                 // optional hyphen
                default:
                    if (ch >= ' ') sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Fallback: pull runs of readable 8-bit and UTF-16LE characters out of binary data.</summary>
    internal static string ExtractPrintableRuns(byte[] data)
    {
        const int MinRun = 4;
        var sb = new StringBuilder();
        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length >= MinRun) sb.Append(run).Append('\n');
            run.Clear();
        }

        // 8-bit text. Bytes 80-9F are curly quotes, dashes and so on in Windows-1252.
        string ansi = Encoding.GetEncoding(1252).GetString(data);
        foreach (char ch in ansi)
        {
            if (!char.IsControl(ch) || ch == '\t')
                run.Append(ch);
            else
                Flush();
        }
        Flush();

        // UTF-16LE text
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            char c = (char)(data[i] | (data[i + 1] << 8));
            if ((c >= 0x20 && c < 0xD800 && !char.IsControl(c)) || c == '\t')
                run.Append(c);
            else
                Flush();
        }
        Flush();

        return sb.ToString();
    }
}
