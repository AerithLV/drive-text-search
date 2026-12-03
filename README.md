<img src="docs/icon.png" width="96" align="right" alt="App icon: USB stick with a magnifying glass">

# Drive Text Search

A small Windows 11 app that searches every document on a USB / removable drive (or any folder) for a word or phrase.

## Download

Get `DriveTextSearch.exe` from the [Releases](../../releases) page. It's one file and needs no installation, so just run it. Windows SmartScreen may warn about it the first time because the exe isn't code-signed: click **More info**, then **Run anyway**.

## What it searches

| Type | Extensions |
|---|---|
| Word | .doc, .dot (Word 97–2003), .docx, .docm, .dotx, .dotm, .rtf, .odt, .ott |
| PDF | .pdf, including scanned PDFs (read with the OCR built into Windows) |
| Text | .txt, .text, .log, .md, .csv, .tsv, .ini, .cfg, .conf, .json, .xml, .htm, .html, .nfo, .srt |
| Excel / PowerPoint | .xlsx, .xlsm, .pptx, .pptm, .ods, .odp |
| Images | .jpg, .jpeg, .png, .tif, .tiff (including multi-page), .bmp (read with OCR) |

Searches look inside headers, footers, footnotes and comments. Line breaks, curly vs. straight quotes, and dash types are ignored, so a phrase still matches when it wraps across lines.

## Scanned PDFs and images (OCR)

Text in pictures is read with the OCR built into Windows:

- **Scanned PDFs:** pages that are only a picture are rendered and OCR'd. Pages that already contain real text are not. You can turn this off with the **Read scanned PDFs (OCR)** checkbox.
- **Image files:** JPG, PNG, TIFF and BMP files are OCR'd when **Images** is ticked. Phone photos taken sideways are rotated upright first, each page of a multi-page TIFF is read, and tiny images such as icons are skipped. Photos with no text in them are ignored and not reported as errors.

Some things to know:

- OCR takes about 1–2 seconds per page or image. A drive full of photos or scanned PDFs will take a while, so untick **Images** if you only need documents.
- OCR can misread words, especially in poor scans or handwriting. Matches it finds are labelled *read by OCR*.
- Windows reads the languages installed on the PC (English is included on English Windows). For other languages, add the language in **Settings › Time & language › Language & region**.

## Build (one time)

1. On a Windows PC, install the .NET 10 SDK: `winget install Microsoft.DotNet.SDK.10`
2. Double-click `build.bat`.
3. The app is `publish\DriveTextSearch.exe`. It's one file, so you can copy it anywhere (including onto the USB stick). It doesn't need .NET installed to run.

You can also build it on a Mac or Linux machine with `dotnet publish -c Release -o publish`.

## Use

1. Plug in the USB drive. It appears in **Search in** automatically. If it doesn't, tick **Show all drives** (some USB hard drives report themselves as local disks) or use **Browse folder…**.
2. Type the text and press **Enter**.
3. Click a file name in the results. A small menu lets you **Open file** or **Open containing folder** (Explorer opens with the file highlighted). The panel below shows every match in that file with your search words highlighted. With the keyboard, use the arrow keys and press Enter for the same menu.
