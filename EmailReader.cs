using System.Text;
using MimeKit;

namespace DriveTextSearch;

/// <summary>Reads saved emails: .eml (and web pages saved as MIME) and Outlook .msg.</summary>
internal static class EmailReader
{
    private const int MaxNesting = 10;

    // ------------------------------------------------------------------ .eml

    public static List<TextSegment> ReadEml(Stream stream, ExtractOptions options, CancellationToken ct)
    {
        MimeMessage message;
        try
        {
            message = MimeMessage.Load(stream, ct);
        }
        catch (FormatException)
        {
            throw new UnsupportedContentException("File is damaged or not a valid email.");
        }
        using (message)
        {
            var result = new List<TextSegment>();
            var attachments = new List<string>();
            AddMessage(message, result, attachments, options, 0);
            Finish(result, attachments, options);
            return result;
        }
    }

    private static void AddMessage(MimeMessage m, List<TextSegment> result, List<string> attachments, ExtractOptions options, int depth)
    {
        result.Add(new TextSegment("Subject, sender and recipients",
            string.Join("\n", m.Subject, m.From, m.To, m.Cc, m.Bcc, m.Headers[HeaderId.Date])));
        if (m.Body is not null) AddPart(m.Body, result, attachments, options, depth);
    }

    private static void AddPart(MimeEntity entity, List<TextSegment> result, List<string> attachments, ExtractOptions options, int depth)
    {
        if (depth > MaxNesting) return;
        switch (entity)
        {
            case MultipartAlternative alternative:
                // The same message twice, as plain text and as HTML: don't count matches twice.
                string? plain = alternative.TextBody, html = alternative.HtmlBody;
                AddBody(result, plain, html);
                foreach (var part in alternative.SelectMany(Leaves).Where(p => p is not TextPart))
                    AddPart(part, result, attachments, options, depth + 1);
                break;
            case Multipart multipart:
                foreach (var part in multipart) AddPart(part, result, attachments, options, depth + 1);
                break;
            case MessagePart { Message: not null } nested:
                AddMessage(nested.Message, result, attachments, options, depth + 1);
                break;
            case TextPart text:
                if (text.FileName is { Length: > 0 } name) attachments.Add(name);
                if (text.IsHtml) AddBody(result, null, text.Text);
                else AddBody(result, text.Text, null);
                break;
            case MimePart part:
                if (part.ContentType.IsMimeType("application", "pkcs7-mime") || part.ContentType.IsMimeType("application", "x-pkcs7-mime"))
                    options.Note?.Invoke("Encrypted or sealed email: only the subject and addresses were searched.");
                else if (part.FileName is { Length: > 0 } file)
                    attachments.Add(file);
                break;
        }
    }

    private static IEnumerable<MimeEntity> Leaves(MimeEntity e) => e is Multipart m ? m.SelectMany(Leaves) : [e];

    // ------------------------------------------------------------------ .msg

    public static List<TextSegment> ReadMsg(CompoundFile cf, ExtractOptions options)
    {
        var result = new List<TextSegment>();
        var attachments = new List<string>();
        AddMsg(cf, cf.Root, result, attachments, options, 0);
        Finish(result, attachments, options);
        return result;
    }

    private static void AddMsg(CompoundFile cf, CompoundFile.Entry storage, List<TextSegment> result,
        List<string> attachments, ExtractOptions options, int depth)
    {
        if (depth > MaxNesting) return;
        // Header size differs between the message itself (32) and one attached to it (24).
        byte[] properties = cf.ReadStream(storage, "__properties_version1.0") ?? [];
        int header = depth == 0 ? 32 : 24;
        byte[]? htmlBytes = cf.ReadStream(storage, "__substg1.0_10130102") ?? cf.ReadStream(storage, "__substg1.0_1013001E");
        // Which alphabet non-Unicode text is in: the message says so, or else its web page version does.
        var western = Encoding.GetEncoding(1252);
        var htmlEncoding = CodePage(Number(properties, header, 0x3FDE0003),
            (htmlBytes is null ? null : TextExtractor.DeclaredCharset(htmlBytes)) ?? western);
        var ansi = CodePage(Number(properties, header, 0x3FFD0003), htmlEncoding.IsSingleByte || htmlEncoding.CodePage is 932 or 936 or 949 or 950 ? htmlEncoding : western);

        string? Text(CompoundFile.Entry from, string id)
        {
            if (cf.ReadStream(from, $"__substg1.0_{id}001F") is { } wide) return Encoding.Unicode.GetString(wide);
            return cf.ReadStream(from, $"__substg1.0_{id}001E") is { } narrow ? ansi.GetString(narrow) : null;
        }

        // Subject, sender (name + address), To, Cc, Bcc
        var top = new[] { "0037", "0C1A", "0C1F", "5D01", "0E04", "0E03", "0E02" }.Select(id => Text(storage, id)).ToList();
        foreach (var r in cf.ChildStorages(storage).Where(s => s.Name.StartsWith("__recip_", StringComparison.OrdinalIgnoreCase)))
            top.Add(Text(r, "39FE") ?? Text(r, "3003"));
        result.Add(new TextSegment("Subject, sender and recipients",
            string.Join("\n", top.Where(t => !string.IsNullOrEmpty(t)).Distinct())));

        string? plain = Text(storage, "1000");
        string? html = htmlBytes is not null ? TextExtractor.DecodeMarkup(htmlBytes, htmlEncoding) : Text(storage, "1013");
        if (string.IsNullOrWhiteSpace(plain) && string.IsNullOrWhiteSpace(html))
        {
            if (cf.ReadStream(storage, "__substg1.0_10090102") is { Length: > 0 })
                options.Note?.Invoke("The text of this email is stored in a way that can't be read; only the subject and addresses were searched.");
        }
        else
        {
            AddBody(result, plain, html);
        }

        foreach (var a in cf.ChildStorages(storage).Where(s => s.Name.StartsWith("__attach_", StringComparison.OrdinalIgnoreCase)))
        {
            if (cf.FindChild(a, "__substg1.0_3701000D") is { Type: 1 } nested)
                AddMsg(cf, nested, result, attachments, options, depth + 1);
            else if ((Text(a, "3707") ?? Text(a, "3704") ?? Text(a, "3001")) is { Length: > 0 } name)
                attachments.Add(name);
        }
    }

    private static int Number(byte[] properties, int start, uint tag)
    {
        for (int p = start; p + 16 <= properties.Length; p += 16)
            if (BitConverter.ToUInt32(properties, p) == tag) return BitConverter.ToInt32(properties, p + 8);
        return 0;
    }

    private static Encoding CodePage(int codePage, Encoding fallback)
    {
        if (codePage <= 0) return fallback;
        try { return Encoding.GetEncoding(codePage); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return fallback; }
    }

    // ------------------------------------------------------------------ shared

    private static void AddBody(List<TextSegment> result, string? plain, string? html)
    {
        bool hasPlain = !string.IsNullOrWhiteSpace(plain);
        if (string.IsNullOrWhiteSpace(html))
        {
            if (hasPlain) result.Add(new TextSegment("Message", plain!));
            return;
        }
        var page = HtmlText.ToSegment("Message", html);
        result.Add(hasPlain ? new TextSegment("Message", plain!, [page.Text, .. page.Variants ?? []]) : page);
    }

    private static void Finish(List<TextSegment> result, List<string> attachments, ExtractOptions options)
    {
        if (attachments.Count == 0) return;
        result.Add(new TextSegment("Attachment names", string.Join("\n", attachments)));

        // Pictures in signatures would make this a constant nuisance, so only mention documents.
        var documents = attachments
            .Where(a => FileTypes.Classify(a).Kind is not (FileKind.None or FileKind.Image or FileKind.PlainText or FileKind.Html))
            .ToList();
        if (documents.Count > 0)
            options.Note?.Invoke("The email was searched, but not what's inside its attachments: " + string.Join(", ", documents) +
                                 ". Save them from the email to search them.");
    }
}
