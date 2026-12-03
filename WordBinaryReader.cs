using System.Text;

namespace DriveTextSearch;

/// <summary>
/// Extracts text from legacy Word 97-2003 (.doc) files by reading the OLE compound file,
/// the FIB and the piece table. Falls back to a printable-string scan for very old/odd files.
/// </summary>
internal static class WordBinaryReader
{
    public static string ExtractText(byte[] data)
    {
        CompoundFile cf;
        try
        {
            cf = new CompoundFile(data);
        }
        catch (Exception)
        {
            return ExtractPrintableRuns(data);
        }

        if (cf.HasRootStream("EncryptedPackage"))
            throw new UnsupportedContentException("Password-protected document.");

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
        if (wIdent != 0xA5EC || nFib < 0xC0) throw new InvalidDataException("Pre-Word 97 format.");

        ushort flags = BitConverter.ToUInt16(wd, 0x0A);
        if ((flags & 0x0100) != 0) throw new UnsupportedContentException("Password-protected document.");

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
    private static string ExtractPrintableRuns(byte[] data)
    {
        const int MinRun = 4;
        var sb = new StringBuilder();
        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length >= MinRun) sb.Append(run).Append('\n');
            run.Clear();
        }

        // 8-bit text
        foreach (byte b in data)
        {
            if (b is >= 0x20 and < 0x7F || b >= 0xA0 || b == (byte)'\t')
                run.Append((char)b);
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

/// <summary>Tiny read-only parser for OLE2 / Compound File Binary containers.</summary>
internal sealed class CompoundFile
{
    private const uint MaxRegSect = 0xFFFFFFFA;
    private const uint NoStream = 0xFFFFFFFF;

    private readonly byte[] _data;
    private readonly int _sectorSize;
    private readonly int _miniSectorSize;
    private readonly uint _miniCutoff;
    private readonly uint[] _fat;
    private readonly uint[] _miniFat = [];
    private readonly byte[] _miniStream = [];
    private readonly List<Entry> _entries = [];

    private sealed record Entry(string Name, byte Type, uint Left, uint Right, uint Child, uint Start, long Size);

    public CompoundFile(byte[] data)
    {
        _data = data;
        if (data.Length < 512 || BitConverter.ToUInt64(data, 0) != 0xE11AB1A1E011CFD0UL)
            throw new InvalidDataException("Not an OLE compound file.");

        int sectorShift = BitConverter.ToUInt16(data, 0x1E);
        int miniShift = BitConverter.ToUInt16(data, 0x20);
        if (sectorShift is < 7 or > 16 || miniShift is < 2 or > 16)
            throw new InvalidDataException("Bad sector size.");

        _sectorSize = 1 << sectorShift;
        _miniSectorSize = 1 << miniShift;
        uint firstDir = U32(data, 0x30);
        _miniCutoff = U32(data, 0x38);
        uint firstMiniFat = U32(data, 0x3C);
        uint numMiniFat = U32(data, 0x40);
        uint firstDifat = U32(data, 0x44);
        uint numDifat = U32(data, 0x48);

        // Locate the FAT sectors via the DIFAT.
        var fatSectors = new List<uint>();
        for (int k = 0; k < 109; k++)
        {
            uint v = U32(data, 0x4C + 4 * k);
            if (v < MaxRegSect) fatSectors.Add(v);
        }
        int perSector = _sectorSize / 4;
        uint difat = firstDifat;
        for (uint i = 0; difat < MaxRegSect && i < numDifat; i++)
        {
            long off = SectorOffset(difat);
            if (off + _sectorSize > data.Length) break;
            for (int j = 0; j < perSector - 1; j++)
            {
                uint v = U32(data, off + 4 * j);
                if (v < MaxRegSect) fatSectors.Add(v);
            }
            difat = U32(data, off + 4 * (perSector - 1));
        }

        var fat = new List<uint>(fatSectors.Count * perSector);
        foreach (uint s in fatSectors)
        {
            long off = SectorOffset(s);
            for (int j = 0; j < perSector; j++)
            {
                long p = off + 4 * j;
                fat.Add(p + 4 <= data.Length ? U32(data, p) : 0xFFFFFFFE);
            }
        }
        _fat = fat.ToArray();

        // Directory
        byte[] dir = ReadChain(firstDir, long.MaxValue, mini: false);
        for (int off = 0; off + 128 <= dir.Length; off += 128)
        {
            int nameLen = BitConverter.ToUInt16(dir, off + 0x40);
            string name = nameLen is >= 2 and <= 64 ? Encoding.Unicode.GetString(dir, off, nameLen - 2) : "";
            long size = sectorShift == 9
                ? BitConverter.ToUInt32(dir, off + 0x78)
                : (long)Math.Min(BitConverter.ToUInt64(dir, off + 0x78), (ulong)long.MaxValue);
            _entries.Add(new Entry(
                name,
                dir[off + 0x42],
                U32(dir, off + 0x44),
                U32(dir, off + 0x48),
                U32(dir, off + 0x4C),
                U32(dir, off + 0x74),
                size));
        }
        if (_entries.Count == 0 || _entries[0].Type != 5)
            throw new InvalidDataException("Missing root entry.");

        if (numMiniFat > 0 && firstMiniFat < MaxRegSect)
            _miniFat = ToUInts(ReadChain(firstMiniFat, long.MaxValue, mini: false));

        var root = _entries[0];
        if (root.Start < MaxRegSect && root.Size > 0)
            _miniStream = ReadChain(root.Start, root.Size, mini: false);
    }

    public bool HasRootStream(string name) => FindRootChild(name) is { Type: 2 };

    public byte[]? ReadRootStream(string name)
    {
        var e = FindRootChild(name);
        if (e is null || e.Type != 2) return null;
        if (e.Size == 0) return [];
        return ReadChain(e.Start, e.Size, mini: e.Size < _miniCutoff);
    }

    /// <summary>Searches the root storage's children (a red-black tree) for a stream name.</summary>
    private Entry? FindRootChild(string name)
    {
        var stack = new Stack<uint>();
        var seen = new HashSet<uint>();
        stack.Push(_entries[0].Child);
        while (stack.Count > 0)
        {
            uint id = stack.Pop();
            if (id == NoStream || id >= _entries.Count || !seen.Add(id)) continue;
            var e = _entries[(int)id];
            if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) return e;
            stack.Push(e.Left);
            stack.Push(e.Right);
        }
        return null;
    }

    private byte[] ReadChain(uint start, long size, bool mini)
    {
        int secSize = mini ? _miniSectorSize : _sectorSize;
        uint[] table = mini ? _miniFat : _fat;
        byte[] source = mini ? _miniStream : _data;

        using var buffer = new MemoryStream();
        uint sid = start;
        int guard = 0;
        while (sid < MaxRegSect && buffer.Length < size)
        {
            if (sid >= table.Length || ++guard > table.Length + 1)
                throw new InvalidDataException("Corrupt sector chain.");
            long off = mini ? (long)sid * secSize : SectorOffset(sid);
            if (off >= source.Length)
                throw new InvalidDataException("Sector outside file.");
            int count = (int)Math.Min(secSize, source.Length - off);
            buffer.Write(source, (int)off, count);
            sid = table[sid];
        }

        if (size != long.MaxValue && buffer.Length > size)
            buffer.SetLength(size);
        return buffer.ToArray();
    }

    private long SectorOffset(uint sid) => ((long)sid + 1) * _sectorSize;

    private static uint U32(byte[] b, long offset) => BitConverter.ToUInt32(b, (int)offset);

    private static uint[] ToUInts(byte[] bytes)
    {
        var result = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, result, 0, result.Length * 4);
        return result;
    }
}
