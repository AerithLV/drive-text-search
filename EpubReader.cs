using System.IO.Compression;
using System.Xml;

namespace DriveTextSearch;

/// <summary>Reads e-books (.epub): a zip of web pages plus a list that says in which order to read them.</summary>
internal static class EpubReader
{
    public static IEnumerable<TextSegment> Read(string path)
    {
        using var zip = TextExtractor.OpenZip(path);
        var pages = PagesInOrder(zip);
        if (pages.Count == 0) throw new UnsupportedContentException("No pages found inside the e-book (damaged?).");

        if (zip.GetEntry("META-INF/encryption.xml") is { } encryption)
        {
            // Books often have scrambled fonts, which is fine; scrambled pages mean copy protection.
            using var r = TextExtractor.OpenXml(encryption);
            while (r.Read())
                if (r is { NodeType: XmlNodeType.Element, LocalName: "CipherReference" } && r.GetAttribute("URI") is { } uri &&
                    pages.Any(p => p.FullName.Equals(Uri.UnescapeDataString(uri), StringComparison.OrdinalIgnoreCase)))
                    throw new UnsupportedContentException("Copy-protected (DRM) e-book.");
        }

        for (int i = 0; i < pages.Count; i++)
        {
            if (pages[i].Length > 100L * 1024 * 1024) throw new UnsupportedContentException("Embedded page is unreasonably large.");
            using var stream = pages[i].Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            yield return HtmlText.ToSegment($"Part {i + 1} of {pages.Count}", TextExtractor.DecodeMarkup(buffer.ToArray()));
        }
    }

    private static List<ZipArchiveEntry> PagesInOrder(ZipArchive zip)
    {
        try
        {
            if (FindPackage(zip) is { } package)
            {
                string folder = package.FullName[..(package.FullName.LastIndexOf('/') + 1)];
                var files = new Dictionary<string, string>();
                var pages = new List<ZipArchiveEntry>();
                using var r = TextExtractor.OpenXml(package);
                while (r.Read())
                {
                    if (r.NodeType != XmlNodeType.Element) continue;
                    if (r.LocalName == "item" && r.GetAttribute("id") is { } id)
                        files[id] = r.GetAttribute("href") ?? "";
                    else if (r.LocalName == "itemref" && files.TryGetValue(r.GetAttribute("idref") ?? "", out var href) &&
                             zip.GetEntry(Resolve(folder, href)) is { } page)
                        pages.Add(page);
                }
                if (pages.Count > 0) return pages;
            }
        }
        catch (XmlException)
        {
            // Damaged list: use every page in the file instead.
        }
        return zip.Entries
            .Where(e => Path.GetExtension(e.FullName).ToLowerInvariant() is ".xhtml" or ".html" or ".htm")
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ZipArchiveEntry? FindPackage(ZipArchive zip)
    {
        if (zip.GetEntry("META-INF/container.xml") is { } container)
        {
            using var r = TextExtractor.OpenXml(container);
            while (r.Read())
                if (r is { NodeType: XmlNodeType.Element, LocalName: "rootfile" } && r.GetAttribute("full-path") is { } full)
                    return zip.GetEntry(full);
        }
        return zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
    }

    private static string Resolve(string folder, string href)
    {
        var parts = new List<string>();
        foreach (string part in (folder + Uri.UnescapeDataString(href.Split('#')[0])).Split('/'))
        {
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (part is not ("" or ".")) parts.Add(part);
        }
        return string.Join('/', parts);
    }
}
