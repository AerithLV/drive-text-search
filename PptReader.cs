using System.Text;

namespace DriveTextSearch;

/// <summary>Reads slide text from legacy PowerPoint 97-2003 (.ppt) files.</summary>
internal sealed class PptReader
{
    private const int DocumentContainer = 0x3E8, SlidePersist = 0x3F3, HeadersFooters = 0xFD9, TextChars = 0xFA0,
        TextBytes = 0xFA8, CString = 0xFBA, SlideListWithText = 0xFF0, UserEdit = 0xFF5, PersistDirectory = 0x1772,
        Comment = 0x2EE0, BinaryTagData = 0x138B;

    private readonly byte[] _d;

    private PptReader(byte[] data) => _d = data;

    public static List<TextSegment> Read(CompoundFile cf)
    {
        byte[] document = cf.ReadRootStream("PowerPoint Document")
            ?? throw new UnsupportedContentException("PowerPoint 95 or older format (not supported).");
        byte[] currentUser = cf.ReadRootStream("Current User") ?? [];
        if (cf.HasRootStream("EncryptedSummary") ||
            (currentUser.Length >= 16 && BitConverter.ToUInt32(currentUser, 12) == 0xF3D1C4DF))
            throw new UnsupportedContentException("Password-protected presentation.");

        var reader = new PptReader(document);
        try
        {
            if (currentUser.Length >= 20)
                return reader.ReadCurrentVersion(BitConverter.ToUInt32(currentUser, 16));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            // Damaged index: fall through and collect all the text there is.
        }
        var all = new StringBuilder();
        reader.Collect(0, document.Length, 0, all);
        if (all.Length == 0) throw new UnsupportedContentException("PowerPoint 95 or older format, or damaged (not supported).");
        return [new TextSegment(null, all.ToString())];
    }

    /// <summary>A .ppt can still contain older versions of its slides. The index at the end says which are current.</summary>
    private List<TextSegment> ReadCurrentVersion(uint editOffset)
    {
        var offsets = new Dictionary<uint, uint>();
        uint documentId = 0;
        var seen = new HashSet<uint>();
        for (uint edit = editOffset; edit != 0 && seen.Add(edit);)
        {
            var e = RecordAt(edit);
            if (e.Type != UserEdit) throw new InvalidDataException("bad edit record");
            if (documentId == 0) documentId = U32(e.Start + 16);
            var dir = RecordAt(U32(e.Start + 12));
            if (dir.Type != PersistDirectory) throw new InvalidDataException("bad index");
            for (int p = dir.Start; p + 4 <= dir.End;)
            {
                uint head = U32(p);
                p += 4;
                for (uint i = 0; i < head >> 20 && p + 4 <= dir.End; i++, p += 4)
                    offsets.TryAdd((head & 0xFFFFF) + i, U32(p)); // newest first, so older entries don't replace it
            }
            edit = U32(e.Start + 8);
        }

        if (!offsets.TryGetValue(documentId, out uint at)) throw new InvalidDataException("no document");
        var doc = RecordAt(at);
        if (doc.Type != DocumentContainer) throw new InvalidDataException("no document");

        var result = new List<TextSegment>();
        foreach (var child in Records(doc.Start, doc.End))
        {
            if (child.Type == HeadersFooters)
            {
                var sb = new StringBuilder();
                Collect(child.Start, child.End, HeadersFooters, sb);
                if (sb.Length > 0) result.Add(new TextSegment("Header or footer", sb.ToString()));
            }
            if (child.Type != SlideListWithText || child.Instance is not (0 or 2)) continue; // 1 = master slides

            // Each slide's entry is followed by its title and body text; text boxes are in the slide itself.
            int number = 0;
            StringBuilder? text = null;
            foreach (var r in Records(child.Start, child.End))
            {
                if (r.Type == SlidePersist)
                {
                    Flush();
                    number++;
                    text = new StringBuilder();
                    if (offsets.TryGetValue(U32(r.Start), out uint slideAt))
                    {
                        var slide = RecordAt(slideAt);
                        Collect(slide.Start, slide.End, slide.Type, text);
                    }
                }
                else if (text is not null)
                {
                    AppendText(r, SlideListWithText, text);
                }
            }
            Flush();

            void Flush()
            {
                if (text is { Length: > 0 })
                    result.Add(new TextSegment(child.Instance == 0 ? $"Slide {number}" : "Speaker notes", text.ToString()));
            }
        }
        return result;
    }

    private readonly record struct Record(int Type, int Instance, bool IsContainer, int Start, int End);

    private Record RecordAt(uint offset)
    {
        if (offset + 8L > _d.Length) throw new InvalidDataException("offset outside file");
        int p = (int)offset;
        int head = BitConverter.ToUInt16(_d, p);
        long end = p + 8L + U32(p + 4);
        return new Record(BitConverter.ToUInt16(_d, p + 2), head >> 4, (head & 0xF) == 0xF, p + 8, (int)Math.Min(end, _d.Length));
    }

    private IEnumerable<Record> Records(int start, int end)
    {
        for (int p = start; p + 8 <= end;)
        {
            var r = RecordAt((uint)p);
            if (r.End > end) r = r with { End = end };
            yield return r;
            p = r.End;
        }
    }

    private void Collect(int start, int end, int parentType, StringBuilder sb, int depth = 0)
    {
        if (depth > 40) return;
        foreach (var r in Records(start, end))
        {
            if (r.IsContainer) Collect(r.Start, r.End, r.Type, sb, depth + 1);
            else AppendText(r, parentType, sb);
        }
    }

    private void AppendText(Record r, int parentType, StringBuilder sb)
    {
        int len = r.End - r.Start;
        if (r.Type == TextBytes)
            sb.Append(Encoding.Latin1.GetString(_d, r.Start, len)).Append('\n');
        else if (r.Type == TextChars || (r.Type == CString && parentType is Comment or HeadersFooters))
            sb.Append(Encoding.Unicode.GetString(_d, r.Start, len & ~1)).Append('\n');
        else if (r.Type is 0xF00D or BinaryTagData) // text box in a drawing / slide comments; not marked as containers
            Collect(r.Start, r.End, r.Type, sb, 1);
    }

    private uint U32(int p) => BitConverter.ToUInt32(_d, p);
}
