using System.Text;

namespace DriveTextSearch;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Needed for Windows-1252 and other legacy code pages used by .doc / .rtf / old .txt files.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
