using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace DriveTextSearch.Tests;

/// <summary>A temporary folder that gets searched the way the app does it.</summary>
public sealed class Sandbox : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("dts-test-").FullName;

    static Sandbox()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }

    public Sandbox() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    public void Dispose() => Directory.Delete(Root, recursive: true);

    public Sandbox Text(string name, string content) => Bytes(name, new UTF8Encoding(false).GetBytes(content));

    public Sandbox Bytes(string name, byte[] content)
    {
        File.WriteAllBytes(Path.Combine(Root, name), content);
        return this;
    }

    public Sandbox Zip(string name, params (string Name, string Content)[] parts)
    {
        using var zip = ZipFile.Open(Path.Combine(Root, name), ZipArchiveMode.Create);
        foreach (var (part, content) in parts)
        {
            using var w = new StreamWriter(zip.CreateEntry(part).Open());
            w.Write(content);
        }
        return this;
    }

    internal Result Search(string query, bool ocr = true, bool accents = false, bool wholeWord = false, bool matchCase = false)
    {
        var hits = new System.Collections.Concurrent.ConcurrentBag<SearchHit>();
        var problems = new System.Collections.Concurrent.ConcurrentBag<SearchProblem>();
        var options = new SearchOptions(query, matchCase, wholeWord, (FileCategory)63, ocr, accents);
        new DriveSearcher(options, hits.Add, problems.Add).Run(Root, default);
        return new Result(hits.ToList(), problems.ToList());
    }

    internal sealed record Result(List<SearchHit> Hits, List<SearchProblem> Problems)
    {
        public int Matches => Hits.Sum(h => h.Matches);
        public string Problem => string.Join(" | ", Problems.Select(p => p.Message));
    }
}

/// <summary>Writes minimal OLE files, the container of .xls, .ppt and .msg. Names may be "storage/stream".</summary>
internal static class Ole
{
    public static byte[] Build(params (string Path, byte[] Data)[] streams)
    {
        var names = new List<string> { "Root Entry" };
        var data = new List<byte[]?> { null };
        var children = new List<List<int>> { new() };
        int Folder(string name)
        {
            int i = names.IndexOf(name);
            if (i > 0) return i;
            names.Add(name); data.Add(null); children.Add([]);
            children[0].Add(names.Count - 1);
            return names.Count - 1;
        }
        foreach (var (path, bytes) in streams)
        {
            var parts = path.Split('/');
            int parent = parts.Length > 1 ? Folder(parts[0]) : 0;
            names.Add(parts[^1]); data.Add(bytes); children.Add([]);
            children[parent].Add(names.Count - 1);
        }

        // Sector 0.. = FAT, then directory, then the streams. The small-stream limit is 0, so there's no mini FAT.
        int Sectors(int length) => (length + 511) / 512;
        int dirSectors = Sectors(names.Count * 128), content = dirSectors + data.Sum(d => Sectors(d?.Length ?? 0));
        int fatSectors = 1;
        while (fatSectors * 128 < content + fatSectors) fatSectors++;
        var fat = Enumerable.Repeat(0xFFFFFFFFu, fatSectors * 128).ToArray();
        for (int i = 0; i < fatSectors; i++) fat[i] = 0xFFFFFFFD;
        int next = fatSectors;
        uint Allocate(int count)
        {
            if (count == 0) return 0xFFFFFFFE;
            int first = next;
            for (int i = 0; i < count; i++, next++) fat[next] = i == count - 1 ? 0xFFFFFFFE : (uint)next + 1;
            return (uint)first;
        }

        var file = new byte[512 * (1 + fatSectors + content)];
        void Put(int at, params object[] values)
        {
            foreach (var v in values)
            {
                byte[] b = v switch { uint u => BitConverter.GetBytes(u), ushort s => BitConverter.GetBytes(s), byte x => [x], _ => (byte[])v };
                b.CopyTo(file, at);
                at += b.Length;
            }
        }
        uint dirStart = Allocate(dirSectors);
        for (int i = 0; i < names.Count; i++)
        {
            int at = (int)(512 * (dirStart + 1)) + i * 128;
            byte[] name = Encoding.Unicode.GetBytes(names[i]);
            byte[]? d = data[i];
            uint start = d is null ? 0xFFFFFFFE : Allocate(Sectors(d.Length));
            var siblings = children.FirstOrDefault(c => c.Contains(i));
            int place = siblings?.IndexOf(i) ?? -1;
            uint right = siblings is not null && place + 1 < siblings.Count ? (uint)siblings[place + 1] : 0xFFFFFFFF;
            uint child = children[i].Count > 0 ? (uint)children[i][0] : 0xFFFFFFFF;
            Put(at, name);
            Put(at + 0x40, (ushort)(name.Length + 2), (byte)(i == 0 ? 5 : d is null ? 1 : 2), (byte)1, 0xFFFFFFFFu, right, child);
            Put(at + 0x74, start, (uint)(d?.Length ?? 0));
            d?.CopyTo(file, 512 * ((int)start + 1));
        }
        Put(0, 0xE011CFD0u, 0xE11AB1A1u);
        Put(0x18, (ushort)0x3E, (ushort)3, (ushort)0xFFFE, (ushort)9, (ushort)6);
        Put(0x2C, (uint)fatSectors, dirStart, 0u, 0u, 0xFFFFFFFEu, 0u, 0xFFFFFFFEu, 0u);
        for (int i = 0; i < 109; i++) Put(0x4C + i * 4, i < fatSectors ? (uint)i : 0xFFFFFFFFu);
        for (int i = 0; i < fat.Length; i++) Put(512 + i * 4, fat[i]);
        return file;
    }

    /// <summary>An Excel record: type, length, content.</summary>
    public static byte[] Biff(int type, params object[] content)
    {
        byte[] body = Join(content);
        return Join((ushort)type, (ushort)body.Length, body);
    }

    /// <summary>A PowerPoint record.</summary>
    public static byte[] Ppt(int type, bool container, int instance, params object[] content)
    {
        byte[] body = Join(content);
        return Join((ushort)(instance << 4 | (container ? 0xF : 0)), (ushort)type, (uint)body.Length, body);
    }

    public static byte[] Join(params object[] values) => values.SelectMany(v => v switch
    {
        byte b => [b],
        ushort s => BitConverter.GetBytes(s),
        uint u => BitConverter.GetBytes(u),
        int i => BitConverter.GetBytes(i),
        double d => BitConverter.GetBytes(d),
        string s => Encoding.Latin1.GetBytes(s),
        byte[] b => b,
        _ => throw new ArgumentException(v.GetType().Name),
    }).ToArray();
}
