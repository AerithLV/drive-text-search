using System.Text.Json;

namespace DriveTextSearch;

/// <summary>Options remembered between runs. What you search for is deliberately not saved.</summary>
internal sealed class AppSettings
{
    public bool MatchCase { get; set; }
    public bool WholeWord { get; set; }
    public bool IgnoreAccents { get; set; }
    public bool Word { get; set; } = true;
    public bool Pdf { get; set; } = true;
    public bool Text { get; set; } = true;
    public bool Office { get; set; } = true;
    public bool MailAndBooks { get; set; } = true;
    public bool Images { get; set; } = true;
    public bool Ocr { get; set; } = true;
    public bool ShowAllDrives { get; set; }
    public string? Folder { get; set; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DriveTextSearch", "settings.json");

    public static AppSettings Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new AppSettings(); // first run, or an unreadable file
        }
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember options shouldn't get in the way.
        }
    }
}
