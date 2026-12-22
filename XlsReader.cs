using System.Globalization;
using System.Text;

namespace DriveTextSearch;

/// <summary>Reads cell text from legacy Excel (.xls) workbooks: Excel 5/95 (BIFF5) and 97-2003 (BIFF8).</summary>
internal sealed class XlsReader
{
    private const int Bof = 0x809, Eof = 0x0A, FilePass = 0x2F, CodePage = 0x42, DateMode = 0x22, Continue = 0x3C,
        BoundSheet = 0x85, Format = 0x41E, Xf = 0xE0, Sst = 0xFC, LabelSst = 0xFD, Label = 0x204, RString = 0xD6,
        Number = 0x203, Rk = 0x27E, MulRk = 0xBD, BoolErr = 0x205, Formula = 0x06, StringResult = 0x207, Txo = 0x1B6,
        Note = 0x1C;

    private readonly byte[] _d;
    private readonly CultureInfo _culture;
    private bool _biff8 = true;
    private bool _date1904;
    private Encoding _ansi = Encoding.GetEncoding(1252);
    private readonly Dictionary<int, string> _formats = [];
    private readonly List<int> _cellFormats = [];
    private readonly Dictionary<int, string> _sheetNames = []; // position in the stream → name
    private List<string> _strings = [];

    private XlsReader(byte[] data, CultureInfo culture) => (_d, _culture) = (data, culture);

    public static IEnumerable<TextSegment> Read(byte[] workbook, CultureInfo culture) => new XlsReader(workbook, culture).Read();

    private IEnumerable<TextSegment> Read()
    {
        if (_d.Length < 8 || U16(0) != Bof) throw new InvalidDataException("not a workbook");
        _biff8 = U16(4) >= 0x600;

        SheetTextBuilder? sheet = null;
        var boxes = new StringBuilder();
        string sheetName = "";
        int row = -1;
        int pos = 0;

        while (pos + 4 <= _d.Length)
        {
            int start = pos, type = U16(pos), len = U16(pos + 2), p = pos + 4;
            pos = p + len;
            if (pos > _d.Length) break;

            switch (type)
            {
                case FilePass:
                    throw new UnsupportedContentException("Password-protected workbook.");
                case CodePage when len >= 2:
                    SetCodePage(U16(p));
                    break;
                case DateMode when len >= 2:
                    _date1904 = U16(p) == 1;
                    break;
                case BoundSheet when len >= 8:
                    _sheetNames[BitConverter.ToInt32(_d, p)] = _biff8
                        ? Chars(p + 8, _d[p + 6], (_d[p + 7] & 1) != 0, pos)
                        : Ansi(p + 7, _d[p + 6], pos);
                    break;
                case Format when len >= 3:
                    _formats[U16(p)] = _biff8
                        ? Chars(p + 5, U16(p + 2), (_d[p + 4] & 1) != 0, pos)
                        : Ansi(p + 3, _d[p + 2], pos);
                    break;
                case Xf when len >= 4:
                    _cellFormats.Add(U16(p + 2));
                    break;
                case Sst:
                    var parts = new List<(int, int)> { (p, len) };
                    while (pos + 4 <= _d.Length && U16(pos) == Continue)
                    {
                        int l = U16(pos + 2);
                        if (pos + 4 + l > _d.Length) break;
                        parts.Add((pos + 4, l));
                        pos += 4 + l;
                    }
                    _strings = new SharedStrings(_d, parts).Read();
                    break;

                case Bof when _sheetNames.TryGetValue(start, out var name):
                    foreach (var s in Finish()) yield return s;
                    sheetName = name;
                    sheet = new SheetTextBuilder($"Sheet \"{name}\"");
                    row = -1;
                    break;

                case LabelSst or Label or RString or Number or Rk or MulRk or BoolErr or Formula when sheet is not null && len >= 6:
                    int r = U16(p);
                    if (r != row && row >= 0) sheet.EndRow();
                    row = r;
                    AddCells(sheet, type, p, len, ref pos);
                    if (sheet.IsFull) yield return sheet.Take();
                    break;

                // Text boxes and comments: the text follows in a CONTINUE record.
                case Txo when _biff8 && len >= 12 && U16(p + 10) > 0 && pos + 5 <= _d.Length && U16(pos) == Continue:
                    int left = U16(p + 10);
                    while (left > 0 && pos + 5 <= _d.Length && U16(pos) == Continue)
                    {
                        int l = U16(pos + 2), end = Math.Min(_d.Length, pos + 4 + l);
                        bool wide = (_d[pos + 4] & 1) != 0;
                        string text = Chars(pos + 5, left, wide, end);
                        if (text.Length == 0) break;
                        boxes.Append(text);
                        left -= text.Length;
                        pos = end;
                    }
                    boxes.Append('\n');
                    break;
                case Note when !_biff8 && len > 6:
                    boxes.Append(Ansi(p + 6, len - 6, pos)).Append('\n');
                    break;
            }
        }
        foreach (var s in Finish()) yield return s;

        IEnumerable<TextSegment> Finish()
        {
            if (sheet is not null) yield return sheet.Take();
            if (boxes.Length > 0) yield return new TextSegment($"Sheet \"{sheetName}\", comment or text box", boxes.ToString());
            boxes.Clear();
        }
    }

    private void AddCells(SheetTextBuilder sheet, int type, int p, int len, ref int pos)
    {
        int xf = U16(p + 4), end = p + len;
        switch (type)
        {
            case LabelSst when len >= 10:
                int i = BitConverter.ToInt32(_d, p + 6);
                if (i >= 0 && i < _strings.Count) sheet.AddCell(_strings[i]);
                break;
            case Label or RString when len >= 8:
                int count = U16(p + 6);
                sheet.AddCell(!_biff8 ? Ansi(p + 8, count, end)
                    : len >= 9 ? Chars(p + 9, count, (_d[p + 8] & 1) != 0, end) : "");
                break;
            case Number when len >= 14:
                AddNumber(sheet, BitConverter.ToDouble(_d, p + 6), xf);
                break;
            case Rk when len >= 10:
                AddNumber(sheet, RkValue(p + 6), xf);
                break;
            case MulRk:
                for (int q = p + 4; q + 6 <= end - 2; q += 6)
                    AddNumber(sheet, RkValue(q + 2), U16(q));
                break;
            case BoolErr when len >= 8 && _d[p + 7] == 0:
                sheet.AddCell(_d[p + 6] != 0 ? "TRUE" : "FALSE");
                break;
            case Formula when len >= 14:
                if (U16(p + 12) != 0xFFFF)
                {
                    AddNumber(sheet, BitConverter.ToDouble(_d, p + 6), xf);
                }
                else if (_d[p + 6] == 1)
                {
                    sheet.AddCell(_d[p + 8] != 0 ? "TRUE" : "FALSE");
                }
                else if (_d[p + 6] == 0)
                {
                    // The text result is in a STRING record, after at most a shared formula/array record.
                    int q = pos;
                    for (int tries = 0; tries < 3 && q + 7 <= _d.Length; tries++)
                    {
                        int l = U16(q + 2);
                        if (U16(q) == StringResult && q + 4 + l <= _d.Length)
                        {
                            int n = U16(q + 4);
                            sheet.AddCell(!_biff8 ? Ansi(q + 6, n, q + 4 + l)
                                : l >= 3 ? Chars(q + 7, n, (_d[q + 6] & 1) != 0, q + 4 + l) : "");
                            pos = q + 4 + l;
                            break;
                        }
                        q += 4 + l;
                    }
                }
                break;
        }
    }

    private void AddNumber(SheetTextBuilder sheet, double value, int xf)
    {
        string? code = xf < _cellFormats.Count ? CellFormat.Code(_cellFormats[xf], _formats) : null;
        var (display, variants) = CellFormat.Render(value, code, _date1904, _culture);
        sheet.AddCell(display, variants);
    }

    private double RkValue(int p)
    {
        int rk = BitConverter.ToInt32(_d, p);
        double v = (rk & 2) != 0 ? rk >> 2 : BitConverter.Int64BitsToDouble((long)(rk & ~3) << 32);
        return (rk & 1) != 0 ? v / 100 : v;
    }

    private void SetCodePage(int cp)
    {
        if (_biff8) return;
        try { _ansi = Encoding.GetEncoding(cp switch { 0x8000 => 10000, 0x8001 => 1252, _ => cp }); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { /* keep Windows-1252 */ }
    }

    private int U16(int p) => BitConverter.ToUInt16(_d, p);

    private string Ansi(int p, int count, int end) => _ansi.GetString(_d, p, Math.Clamp(end - p, 0, count));

    private string Chars(int p, int count, bool wide, int end)
    {
        int bytes = Math.Clamp(end - p, 0, wide ? count * 2 : count);
        return wide ? Encoding.Unicode.GetString(_d, p, bytes & ~1) : Encoding.Latin1.GetString(_d, p, bytes);
    }

    /// <summary>The workbook's string table, which can be cut into pieces at any point, even inside a string.</summary>
    private sealed class SharedStrings(byte[] d, List<(int Start, int Length)> parts)
    {
        private int _part;
        private int _p = parts[0].Start;

        private int End => parts[_part].Start + parts[_part].Length;

        public List<string> Read()
        {
            var result = new List<string>();
            try
            {
                Skip(4);
                int unique = Int32();
                for (int i = 0; i < unique; i++) result.Add(OneString());
            }
            catch (EndOfStreamException)
            {
                // damaged table: keep what was readable
            }
            return result;
        }

        private string OneString()
        {
            int count = Int16();
            int flags = Byte();
            int runs = (flags & 8) != 0 ? Int16() : 0;
            int extra = (flags & 4) != 0 ? Int32() : 0;
            bool wide = (flags & 1) != 0;

            var sb = new StringBuilder(count);
            while (count > 0)
            {
                if (_p >= End)
                {
                    NextPart();
                    wide = (d[_p++] & 1) != 0; // each piece says again how its characters are stored
                }
                int n = Math.Min(count, (End - _p) / (wide ? 2 : 1));
                if (n == 0) throw new EndOfStreamException();
                sb.Append((wide ? Encoding.Unicode : Encoding.Latin1).GetString(d, _p, wide ? n * 2 : n));
                _p += wide ? n * 2 : n;
                count -= n;
            }
            Skip(runs * 4L + (uint)extra);
            return sb.ToString();
        }

        private void NextPart()
        {
            do
            {
                if (++_part >= parts.Count) { _part = parts.Count - 1; throw new EndOfStreamException(); }
                _p = parts[_part].Start;
            } while (parts[_part].Length == 0);
        }

        private int Byte()
        {
            if (_p >= End) NextPart();
            return d[_p++];
        }

        private int Int16() => Byte() | Byte() << 8;
        private int Int32() => Int16() | Int16() << 16;

        private void Skip(long n)
        {
            while (n > 0)
            {
                if (_p >= End) NextPart();
                int step = (int)Math.Min(n, End - _p);
                _p += step;
                n -= step;
            }
        }
    }
}
