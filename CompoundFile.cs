using System.Text;

namespace DriveTextSearch;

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

    internal sealed record Entry(string Name, byte Type, uint Left, uint Right, uint Child, uint Start, long Size);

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

    public Entry Root => _entries[0];

    public bool HasRootStream(string name) => ReadableStream(FindChild(Root, name));

    public byte[]? ReadRootStream(string name) => ReadStream(Root, name);

    /// <summary>Reads a stream inside a storage ("folder"); null if it isn't there.</summary>
    public byte[]? ReadStream(Entry storage, string name)
    {
        var e = FindChild(storage, name);
        if (!ReadableStream(e)) return null;
        if (e!.Size == 0) return [];
        return ReadChain(e.Start, e.Size, mini: e.Size < _miniCutoff);
    }

    public Entry? FindChild(Entry storage, string name) =>
        Children(storage).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<Entry> ChildStorages(Entry storage) => Children(storage).Where(e => e.Type == 1);

    private static bool ReadableStream(Entry? e) => e is { Type: 2 };

    /// <summary>Walks a storage's children, which are stored as a red-black tree.</summary>
    private IEnumerable<Entry> Children(Entry storage)
    {
        var stack = new Stack<uint>();
        var seen = new HashSet<uint>();
        stack.Push(storage.Child);
        while (stack.Count > 0)
        {
            uint id = stack.Pop();
            if (id == NoStream || id >= _entries.Count || !seen.Add(id)) continue;
            var e = _entries[(int)id];
            yield return e;
            stack.Push(e.Right);
            stack.Push(e.Left);
        }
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
