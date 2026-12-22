using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace DriveTextSearch;

internal sealed class MainForm : Form
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    // --- controls
    private readonly ComboBox _driveCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
    private readonly Button _refreshButton = new() { Text = "Refresh", AutoSize = true };
    private readonly Button _browseButton = new() { Text = "Browse folder…", AutoSize = true };
    private readonly CheckBox _allDrivesCheck = new() { Text = "Show all drives (built-in and network too)", AutoSize = true };

    private readonly TextBox _queryBox = new() { PlaceholderText = "Type the word or phrase to find…" };
    private readonly CheckBox _matchCaseCheck = new() { Text = "Match case", AutoSize = true };
    private readonly CheckBox _wholeWordCheck = new() { Text = "Whole word", AutoSize = true };
    private readonly CheckBox _accentsCheck = new() { Text = "Ignore accents", AutoSize = true };
    private readonly Button _exportButton = new() { Text = "Export results…", AutoSize = true, Enabled = false };
    private readonly Button _searchButton = new() { Text = "Search", AutoSize = true, MinimumSize = new Size(110, 0) };

    private readonly CheckBox _wordCheck = new() { Text = "Word (.doc .docx .rtf .odt)", AutoSize = true, Checked = true };
    private readonly CheckBox _pdfCheck = new() { Text = "PDF", AutoSize = true, Checked = true };
    private readonly CheckBox _textCheck = new() { Text = "Text (.txt .csv .log .md …)", AutoSize = true, Checked = true };
    private readonly CheckBox _officeCheck = new() { Text = "Excel / PowerPoint (.xls .xlsx .ppt .pptx .ods .odp)", AutoSize = true, Checked = true };
    private readonly CheckBox _mailCheck = new() { Text = "Email / e-books (.eml .msg .epub)", AutoSize = true, Checked = true };
    private readonly CheckBox _imageCheck = new() { Text = "Images (.jpg .png .tif — OCR)", AutoSize = true, Checked = true };
    private readonly CheckBox _ocrCheck = new() { Text = "Read scanned PDFs (OCR, slower)", AutoSize = true, Checked = true };
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 15000 };

    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly ListView _resultsList = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
        HideSelection = false, ShowItemToolTips = true,
    };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _previewTab = new("Matches in selected file");
    private readonly TabPage _problemsTab = new("Couldn't search (0)");
    private readonly RichTextBox _previewBox = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, DetectUrls = false,
        BackColor = SystemColors.Window, Font = new Font("Segoe UI", 10F),
    };
    private readonly ListView _problemsList = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, ShowItemToolTips = true,
    };

    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _aboutLink = new("About") { IsLink = true };
    private readonly ToolStripStatusLabel _statusLabel = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Visible = false };

    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 200 };
    private readonly System.Windows.Forms.Timer _deviceTimer = new() { Interval = 1000 };

    private readonly Font _boldFont;
    private readonly Font _italicFont;

    // --- search state
    private CancellationTokenSource? _cts;
    private DriveSearcher? _searcher;
    private SearchOptions? _lastOptions;
    private readonly AppSettings _settings = AppSettings.Load(AppSettings.DefaultPath);
    private string? _wantedRoot; // the drive the user chose, even while it's unplugged
    private readonly ConcurrentQueue<SearchHit> _pendingHits = new();
    private readonly ConcurrentQueue<SearchProblem> _pendingProblems = new();
    private int _totalMatches;
    private int _sortColumn = -1;
    private bool _sortDescending;

    private sealed record DriveItem(string Root, string Display, bool IsFolder)
    {
        public override string ToString() => Display;
    }

    public MainForm()
    {
        SuspendLayout();

        Text = "Drive Text Search";
        using (var iconStream = typeof(MainForm).Assembly.GetManifestResourceStream("DriveTextSearch.app.ico"))
        {
            if (iconStream is not null) Icon = new Icon(iconStream);
        }
        Font = new Font("Segoe UI", 9F);
        MinimumSize = new Size(900, 520);
        StartPosition = FormStartPosition.CenterScreen;

        _boldFont = new Font(_previewBox.Font, FontStyle.Bold);
        _italicFont = new Font(_previewBox.Font, FontStyle.Italic);

        // Row 1: where to search
        var driveRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0) };
        _allDrivesCheck.Margin = new Padding(8, 6, 3, 3);
        driveRow.Controls.AddRange(new Control[] { MakeLabel("Search in:"), _driveCombo, _refreshButton, _browseButton, _allDrivesCheck });

        // Row 2: what to search for
        var queryRow = new TableLayoutPanel { ColumnCount = 7, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 0) };
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        queryRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _queryBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _queryBox.Font = new Font("Segoe UI", 11F);
        _matchCaseCheck.Anchor = AnchorStyles.Left;
        _wholeWordCheck.Anchor = AnchorStyles.Left;
        _accentsCheck.Anchor = AnchorStyles.Left;
        _searchButton.Anchor = AnchorStyles.Left;
        _exportButton.Anchor = AnchorStyles.Left;
        queryRow.Controls.Add(MakeLabel("Search for:", anchored: true), 0, 0);
        queryRow.Controls.Add(_queryBox, 1, 0);
        queryRow.Controls.Add(_matchCaseCheck, 2, 0);
        queryRow.Controls.Add(_wholeWordCheck, 3, 0);
        queryRow.Controls.Add(_accentsCheck, 4, 0);
        queryRow.Controls.Add(_searchButton, 5, 0);
        queryRow.Controls.Add(_exportButton, 6, 0);
        _toolTip.SetToolTip(_accentsCheck, "\"cafe\" also finds \"café\", and the other way round.");

        // Row 3: file types
        var typesRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 2, 0, 4) };
        foreach (var cb in new[] { _wordCheck, _pdfCheck, _textCheck, _officeCheck, _mailCheck, _imageCheck, _ocrCheck })
            cb.Margin = new Padding(3, 6, 12, 3);
        _ocrCheck.Margin = new Padding(20, 6, 12, 3);
        typesRow.Controls.AddRange(new Control[] { MakeLabel("File types:"), _wordCheck, _pdfCheck, _textCheck, _officeCheck, _mailCheck, _imageCheck, _ocrCheck });
        ApplySettings();
        ConfigureOcrOption();

        // Results
        _resultsList.Columns.Add("File", 250);
        _resultsList.Columns.Add("Matches", 70, HorizontalAlignment.Right);
        _resultsList.Columns.Add("Type", 55);
        _resultsList.Columns.Add("Modified", 130);
        _resultsList.Columns.Add("Folder", 400);

        AttachFileActions(_resultsList);

        _problemsList.Columns.Add("File", 300);
        _problemsList.Columns.Add("Reason", 500);
        AttachFileActions(_problemsList);

        _previewTab.Controls.Add(_previewBox);
        _previewTab.Padding = new Padding(6);
        _problemsTab.Controls.Add(_problemsList);
        _tabs.TabPages.Add(_previewTab);
        _tabs.TabPages.Add(_problemsTab);

        _split.Panel1.Controls.Add(_resultsList);
        _split.Panel2.Controls.Add(_tabs);

        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10, 8, 10, 4) };
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.Controls.Add(driveRow, 0, 0);
        main.Controls.Add(queryRow, 0, 1);
        main.Controls.Add(typesRow, 0, 2);
        main.Controls.Add(_split, 0, 3);

        _statusStrip.Items.AddRange(new ToolStripItem[] { _statusLabel, _progress, _aboutLink });

        Controls.Add(main);
        Controls.Add(_statusStrip);
        main.BringToFront();

        AcceptButton = _searchButton;
        ActiveControl = _queryBox;

        // Events
        _searchButton.Click += async (_, _) => await StartOrStopAsync();
        _refreshButton.Click += (_, _) => RefreshDrives();
        _allDrivesCheck.CheckedChanged += (_, _) => RefreshDrives();
        _driveCombo.SelectionChangeCommitted += (_, _) => _wantedRoot = (_driveCombo.SelectedItem as DriveItem)?.Root;
        _exportButton.Click += (_, _) => ExportResults();
        _aboutLink.Click += (_, _) => ShowAbout();
        _browseButton.Click += (_, _) => BrowseForFolder();
        _resultsList.SelectedIndexChanged += (_, _) => ShowPreview();
        _resultsList.ColumnClick += OnResultsColumnClick;
        _uiTimer.Tick += (_, _) => FlushPending();
        _deviceTimer.Tick += (_, _) => { _deviceTimer.Stop(); RefreshDrives(); };

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1050, 720);
        ResumeLayout(false);
        PerformLayout();

        if (_settings.Folder is { } folder && Directory.Exists(folder))
        {
            _driveCombo.Items.Add(new DriveItem(folder, "Folder: " + folder, true));
            _wantedRoot = folder;
        }
        RefreshDrives();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _split.SplitterDistance = (int)(_split.Height * 0.55);
        FitColumns(_resultsList, 28, 8, 7, 15, 42);
        FitColumns(_problemsList, 40, 60);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cts?.Cancel();
        SaveSettings();
        base.OnFormClosing(e);
    }

    /// <summary>Refresh the drive list automatically when a USB drive is plugged in or removed.</summary>
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == WM_DEVICECHANGE)
        {
            long evt = m.WParam.ToInt64();
            if (evt is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
            {
                // Debounce: Windows sends several messages, and a new drive may need a moment to become ready.
                _deviceTimer.Stop();
                _deviceTimer.Start();
            }
        }
    }

    // ------------------------------------------------------------------ settings

    private void ApplySettings()
    {
        _matchCaseCheck.Checked = _settings.MatchCase;
        _wholeWordCheck.Checked = _settings.WholeWord;
        _accentsCheck.Checked = _settings.IgnoreAccents;
        _wordCheck.Checked = _settings.Word;
        _pdfCheck.Checked = _settings.Pdf;
        _textCheck.Checked = _settings.Text;
        _officeCheck.Checked = _settings.Office;
        _mailCheck.Checked = _settings.MailAndBooks;
        _imageCheck.Checked = _settings.Images;
        _ocrCheck.Checked = _settings.Ocr;
        _allDrivesCheck.Checked = _settings.ShowAllDrives;
    }

    private void SaveSettings()
    {
        _settings.MatchCase = _matchCaseCheck.Checked;
        _settings.WholeWord = _wholeWordCheck.Checked;
        _settings.IgnoreAccents = _accentsCheck.Checked;
        _settings.Word = _wordCheck.Checked;
        _settings.Pdf = _pdfCheck.Checked;
        _settings.Text = _textCheck.Checked;
        _settings.Office = _officeCheck.Checked;
        _settings.MailAndBooks = _mailCheck.Checked;
        if (_ocrCheck.Tag is null) // otherwise they're only off because this PC has no OCR
        {
            _settings.Images = _imageCheck.Checked;
            _settings.Ocr = _ocrCheck.Checked;
        }
        _settings.ShowAllDrives = _allDrivesCheck.Checked;
        _settings.Folder = _driveCombo.SelectedItem is DriveItem { IsFolder: true } folder ? folder.Root : null;
        _settings.Save(AppSettings.DefaultPath);
    }

    // ------------------------------------------------------------------ drives

    private void RefreshDrives()
    {
        var folders = _driveCombo.Items.OfType<DriveItem>().Where(d => d.IsFolder).ToList();

        _driveCombo.BeginUpdate();
        _driveCombo.Items.Clear();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                bool usbDisk = d.DriveType == DriveType.Fixed && ExternalDrives.IsExternal(d.Name);
                bool removable = d.DriveType == DriveType.Removable || usbDisk;
                if (!removable && !_allDrivesCheck.Checked) continue;
                if (d.DriveType is DriveType.Unknown or DriveType.NoRootDirectory) continue;

                string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "(no label)" : d.VolumeLabel;
                string display = $"{d.Name}   {label}   —   {(usbDisk ? "USB / external disk" : DriveKindName(d.DriveType))}, {FormatSize(d.TotalSize)}";
                _driveCombo.Items.Add(new DriveItem(d.Name, display, false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        foreach (var f in folders)
            _driveCombo.Items.Add(f);
        _driveCombo.EndUpdate();

        // Never switch to another drive by ourselves: if the chosen one is gone, choose nothing until it's back.
        _wantedRoot ??= _driveCombo.Items.OfType<DriveItem>().FirstOrDefault()?.Root;
        var match = _driveCombo.Items.OfType<DriveItem>().FirstOrDefault(d => d.Root == _wantedRoot);
        if (match is not null) _driveCombo.SelectedItem = match;
        else _driveCombo.SelectedIndex = -1;

        if (_cts is null)
        {
            _statusLabel.Text =
                _driveCombo.Items.Count == 0 ? "No USB drives found. Plug one in, tick \"Show all drives\", or use Browse folder…"
                : match is null ? $"{_wantedRoot} isn't in the list any more. Plug it back in, or pick another drive."
                : "Ready. Type what to look for and press Enter.";
        }
    }

    private void BrowseForFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose a folder to search (all sub-folders are included)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var item = _driveCombo.Items.OfType<DriveItem>().FirstOrDefault(d => d.IsFolder && d.Root == dialog.SelectedPath)
                   ?? new DriveItem(dialog.SelectedPath, "Folder: " + dialog.SelectedPath, true);
        if (!_driveCombo.Items.Contains(item))
            _driveCombo.Items.Add(item);
        _driveCombo.SelectedItem = item;
        _wantedRoot = item.Root;
    }

    private static string DriveKindName(DriveType type) => type switch
    {
        DriveType.Removable => "USB / removable",
        DriveType.Fixed => "local disk",
        DriveType.Network => "network",
        DriveType.CDRom => "CD/DVD",
        DriveType.Ram => "RAM disk",
        _ => "drive",
    };

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.#} {units[unit]}";
    }

    // ------------------------------------------------------------------ searching

    private async Task StartOrStopAsync()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            _searchButton.Enabled = false;
            _statusLabel.Text = "Stopping…";
            return;
        }

        if (_driveCombo.SelectedItem is not DriveItem target)
        {
            MessageBox.Show(this, "Pick a drive or folder to search first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string query = _queryBox.Text.Trim();
        if (TextNormalizer.Normalize(query).Trim().Length == 0)
        {
            MessageBox.Show(this, "Type the text you want to find.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _queryBox.Focus();
            return;
        }

        var categories = FileCategory.None;
        if (_wordCheck.Checked) categories |= FileCategory.Word;
        if (_pdfCheck.Checked) categories |= FileCategory.Pdf;
        if (_textCheck.Checked) categories |= FileCategory.Text;
        if (_officeCheck.Checked) categories |= FileCategory.OtherOffice;
        if (_mailCheck.Checked) categories |= FileCategory.MailAndBooks;
        if (_imageCheck.Checked && _ocrCheck.Tag is null) categories |= FileCategory.Images;
        if (categories == FileCategory.None)
        {
            MessageBox.Show(this, "Tick at least one file type.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!Directory.Exists(target.Root))
        {
            MessageBox.Show(this, $"{target.Root} isn't available any more (was the drive removed?).", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshDrives();
            return;
        }

        ClearResults();
        var options = new SearchOptions(query, _matchCaseCheck.Checked, _wholeWordCheck.Checked, categories,
            UseOcr: _ocrCheck.Checked && _ocrCheck.Tag is null, IgnoreAccents: _accentsCheck.Checked);
        _lastOptions = options;

        var cts = new CancellationTokenSource();
        _cts = cts;
        var searcher = new DriveSearcher(options, _pendingHits.Enqueue, _pendingProblems.Enqueue);
        _searcher = searcher;
        SetSearching(true);

        var stopwatch = Stopwatch.StartNew();
        string outcome;
        try
        {
            await Task.Run(() => searcher.Run(target.Root, cts.Token), cts.Token);
            outcome = "Done";
        }
        catch (OperationCanceledException)
        {
            outcome = "Stopped";
        }
        catch (Exception ex)
        {
            outcome = "Search ended early (" + ex.GetBaseException().Message + ")";
        }
        stopwatch.Stop();

        FlushPending();
        _cts = null;
        cts.Dispose();
        SetSearching(false);

        int problems = _problemsList.Items.Count;
        _statusLabel.Text =
            $"{outcome} in {stopwatch.Elapsed.TotalSeconds:0.0}s — searched {searcher.FilesScanned:N0} files, " +
            $"{_resultsList.Items.Count:N0} contain \"{query}\" ({_totalMatches:N0} matches)" +
            (problems > 0 ? $"; {problems:N0} couldn't be fully searched (see tab below)." : ".");

        if (_resultsList.Items.Count > 0 && _resultsList.SelectedItems.Count == 0)
            _resultsList.Items[0].Selected = true;
    }

    private void SetSearching(bool searching)
    {
        _searchButton.Text = searching ? "Stop" : "Search";
        _searchButton.Enabled = true;
        foreach (Control c in new Control[] { _driveCombo, _refreshButton, _browseButton, _allDrivesCheck, _queryBox,
                     _matchCaseCheck, _wholeWordCheck, _accentsCheck, _wordCheck, _pdfCheck, _textCheck, _officeCheck, _mailCheck })
            c.Enabled = !searching;
        _ocrCheck.Enabled = !searching && _pdfCheck.Checked && _ocrCheck.Tag is null;
        _imageCheck.Enabled = !searching && _ocrCheck.Tag is null;

        _exportButton.Enabled = !searching && (_resultsList.Items.Count > 0 || _problemsList.Items.Count > 0);
        _progress.Visible = searching;
        if (searching)
        {
            _statusLabel.Text = "Searching…";
            _uiTimer.Start();
        }
        else
        {
            _uiTimer.Stop();
        }
    }

    private void ClearResults()
    {
        _resultsList.Items.Clear();
        _problemsList.Items.Clear();
        _previewBox.Clear();
        _totalMatches = 0;
        _problemsTab.Text = "Couldn't search (0)";
        while (_pendingHits.TryDequeue(out _)) { }
        while (_pendingProblems.TryDequeue(out _)) { }
    }

    /// <summary>Moves results found by the background search into the UI (runs on a timer).</summary>
    private void FlushPending()
    {
        if (!_pendingHits.IsEmpty)
        {
            _resultsList.BeginUpdate();
            while (_pendingHits.TryDequeue(out var hit))
            {
                var item = new ListViewItem(Path.GetFileName(hit.Path)) { Tag = hit, ToolTipText = hit.Path };
                item.SubItems.Add(hit.Matches.ToString("N0"));
                item.SubItems.Add(hit.TypeLabel);
                item.SubItems.Add(hit.Modified == DateTime.MinValue ? "" : hit.Modified.ToString("g"));
                item.SubItems.Add(Path.GetDirectoryName(hit.Path) ?? "");
                _resultsList.Items.Add(item);
                _totalMatches += hit.Matches;
            }
            _resultsList.EndUpdate();
        }

        if (!_pendingProblems.IsEmpty)
        {
            _problemsList.BeginUpdate();
            while (_pendingProblems.TryDequeue(out var problem))
            {
                var item = new ListViewItem(Path.GetFileName(problem.Path)) { Tag = problem, ToolTipText = problem.Path + "\n" + problem.Message };
                item.SubItems.Add(problem.Message);
                _problemsList.Items.Add(item);
            }
            _problemsList.EndUpdate();
            _problemsTab.Text = $"Couldn't search ({_problemsList.Items.Count:N0})";
        }

        if (_cts is not null && _searcher is not null)
        {
            string current = _searcher.CurrentFile;
            _statusLabel.Text =
                $"Searching… {_searcher.FilesScanned:N0} of {_searcher.FilesFound:N0} files checked, " +
                $"{_resultsList.Items.Count:N0} with matches   {current}";
        }
    }

    // ------------------------------------------------------------------ preview

    private void ShowPreview()
    {
        _previewBox.Clear();
        if (_resultsList.SelectedItems.Count == 0 || _resultsList.SelectedItems[0].Tag is not SearchHit hit)
            return;

        _tabs.SelectedTab = _previewTab;
        Append(hit.Path + "\n", _boldFont);
        Append($"{hit.Matches:N0} match{(hit.Matches == 1 ? "" : "es")} — click the file name in the list to open it or its folder.\n\n",
            _italicFont, SystemColors.GrayText);

        var matcher = _lastOptions is null ? null : new TextMatcher(_lastOptions);
        foreach (var snippet in hit.Snippets)
        {
            if (snippet.Location is not null)
                Append(snippet.Location + "\n", _boldFont, SystemColors.GrayText);
            int start = _previewBox.TextLength;
            Append(snippet.Text + "\n\n", _previewBox.Font);
            foreach (var (at, length) in matcher?.Find(snippet.Text) ?? [])
            {
                _previewBox.Select(start + at, length);
                _previewBox.SelectionBackColor = Color.FromArgb(255, 230, 120);
                _previewBox.SelectionColor = Color.Black;
            }
        }

        if (hit.Matches > hit.Snippets.Count)
            Append($"…plus {hit.Matches - hit.Snippets.Count:N0} more matches not shown.\n", _italicFont, SystemColors.GrayText);

        _previewBox.Select(0, 0);
        _previewBox.ScrollToCaret();
    }

    private void Append(string text, Font font, Color? color = null)
    {
        _previewBox.SelectionStart = _previewBox.TextLength;
        _previewBox.SelectionLength = 0;
        _previewBox.SelectionFont = font;
        _previewBox.SelectionColor = color ?? SystemColors.WindowText;
        _previewBox.SelectionBackColor = _previewBox.BackColor;
        _previewBox.SelectedText = text;
    }

    // ------------------------------------------------------------------ export and about

    private void ExportResults()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Export results", Filter = "CSV file (opens in Excel)|*.csv", DefaultExt = "csv",
            FileName = $"Search results {DateTime.Now:yyyy-MM-dd HH.mm}.csv",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            CsvExport.Write(dialog.FileName,
                _resultsList.Items.Cast<ListViewItem>().Select(i => i.Tag).OfType<SearchHit>(),
                _problemsList.Items.Cast<ListViewItem>().Select(i => i.Tag).OfType<SearchProblem>(),
                CultureInfo.CurrentCulture);
            _statusLabel.Text = "Results saved to " + dialog.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Couldn't save the file:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowAbout()
    {
        string notices = "";
        using (var stream = typeof(MainForm).Assembly.GetManifestResourceStream("DriveTextSearch.notices.txt"))
        {
            if (stream is not null) notices = new StreamReader(stream).ReadToEnd().ReplaceLineEndings("\r\n");
        }
        using var about = new Form
        {
            Text = "About Drive Text Search", ClientSize = new Size(640, 460), StartPosition = FormStartPosition.CenterParent,
            Font = Font, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, Padding = new Padding(10),
        };
        about.Controls.Add(new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            BackColor = SystemColors.Window, TabStop = false,
            Text = $"Drive Text Search {Application.ProductVersion.Split('+')[0]}\r\nhttps://github.com/AerithLV/drive-text-search\r\n\r\n{notices}",
        });
        about.ShowDialog(this);
    }

    // ------------------------------------------------------------------ helpers

    private void OnResultsColumnClick(object? sender, ColumnClickEventArgs e)
    {
        _sortDescending = e.Column == _sortColumn ? !_sortDescending : e.Column == 1 || e.Column == 3; // matches/date: biggest first
        _sortColumn = e.Column;
        _resultsList.ListViewItemSorter = new ResultComparer(_sortColumn, _sortDescending);
        _resultsList.Sort();
    }

    private sealed class ResultComparer(int column, bool descending) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            if ((x as ListViewItem)?.Tag is not SearchHit a || (y as ListViewItem)?.Tag is not SearchHit b)
                return 0;
            int r = column switch
            {
                1 => a.Matches.CompareTo(b.Matches),
                2 => string.Compare(a.TypeLabel, b.TypeLabel, StringComparison.OrdinalIgnoreCase),
                3 => a.Modified.CompareTo(b.Modified),
                4 => string.Compare(Path.GetDirectoryName(a.Path), Path.GetDirectoryName(b.Path), StringComparison.CurrentCultureIgnoreCase),
                _ => string.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path), StringComparison.CurrentCultureIgnoreCase),
            };
            return descending ? -r : r;
        }
    }

    /// <summary>
    /// Clicking a file name (or pressing Enter on it, or right-clicking) pops up a small menu:
    /// open the file, or open its folder in Explorer with the file highlighted.
    /// </summary>
    private void AttachFileActions(ListView list)
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        var open = new ToolStripMenuItem("Open file") { Font = new Font(menu.Font, FontStyle.Bold) };
        open.Click += (_, _) => WithSelectedPath(list, OpenPath);
        var folder = new ToolStripMenuItem("Open containing folder (file highlighted)");
        folder.Click += (_, _) => WithSelectedPath(list, ShowInExplorer);
        var copy = new ToolStripMenuItem("Copy full path");
        copy.Click += (_, _) => WithSelectedPath(list, p => Clipboard.SetText(p));
        menu.Items.AddRange(new ToolStripItem[] { open, folder, new ToolStripSeparator(), copy });
        list.ContextMenuStrip = menu; // right-click and the keyboard menu key

        // Left click on a row: select it (which also shows its matches below) and offer the choices.
        list.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var item = list.HitTest(e.Location).Item;
            if (item is null) return;
            item.Selected = true;
            item.Focused = true;
            menu.Show(list, e.Location);
        };

        // Enter on the selected row shows the same choices under that row.
        list.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || list.SelectedItems.Count == 0) return;
            var bounds = list.SelectedItems[0].Bounds;
            menu.Show(list, new Point(bounds.Left + 20, bounds.Bottom));
            e.Handled = e.SuppressKeyPress = true;
        };

        // While a list has focus, Enter must not trigger the Search button.
        list.Enter += (_, _) => AcceptButton = null;
        list.Leave += (_, _) => AcceptButton = _searchButton;
    }

    private static void WithSelectedPath(ListView list, Action<string> action)
    {
        if (list.SelectedItems.Count == 0) return;
        string? path = list.SelectedItems[0].Tag switch
        {
            SearchHit hit => hit.Path,
            SearchProblem problem => problem.Path,
            _ => null,
        };
        if (path is not null) action(path);
    }

    private void OpenPath(string path)
    {
        if (!FileStillThere(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open the file:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Opens the file's folder in Explorer with the file selected/highlighted.</summary>
    private void ShowInExplorer(string path)
    {
        if (!FileStillThere(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open the folder:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private bool FileStillThere(string path)
    {
        if (File.Exists(path)) return true;
        MessageBox.Show(this, $"This file isn't there any more (was the drive removed, or the file moved?):\n\n{path}",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private static void FitColumns(ListView list, params int[] percents)
    {
        int width = list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
        if (width <= 0) return;
        for (int i = 0; i < percents.Length && i < list.Columns.Count; i++)
            list.Columns[i].Width = width * percents[i] / 100;
    }

    /// <summary>Windows only has OCR for languages that are installed; disable the option if there are none.</summary>
    private void ConfigureOcrOption()
    {
        if (WindowsOcr.IsAvailable)
        {
            _toolTip.SetToolTip(_imageCheck,
                "Reads text in pictures (scanned pages, photos of documents, screenshots) with the OCR built into Windows.\n" +
                "Takes about a second per image, so a drive full of photos will take a while. Photos with no text are ignored.");
            _toolTip.SetToolTip(_ocrCheck,
                "PDF pages that are just pictures (scans, photos of documents) are read with the OCR built into Windows.\n" +
                "This takes a second or two per page, and the recognised text can contain mistakes.");
        }
        else
        {
            _ocrCheck.Checked = false;
            _ocrCheck.Enabled = false;
            _ocrCheck.Tag = "unavailable"; // marks OCR as permanently unavailable
            _ocrCheck.Text = "Read scanned PDFs (OCR unavailable)";
            _imageCheck.Checked = false;
            _imageCheck.Enabled = false;
            _imageCheck.Text = "Images (OCR unavailable)";
            _toolTip.SetToolTip(_imageCheck,
                "Searching images needs Windows OCR, and no OCR language is installed.\n" +
                "Add one in Settings › Time & language › Language & region, then restart this app.");
            _toolTip.SetToolTip(_ocrCheck,
                "Windows has no OCR language installed.\n" +
                "Add one in Settings › Time & language › Language & region, then restart this app.");
        }

        _ocrCheck.Enabled = _pdfCheck.Checked && _ocrCheck.Tag is null;
        _pdfCheck.CheckedChanged += (_, _) => _ocrCheck.Enabled = _pdfCheck.Checked && _ocrCheck.Tag is null;
    }

    private static Label MakeLabel(string text, bool anchored = false) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = anchored ? new Padding(3, 0, 6, 0) : new Padding(3, 7, 6, 3),
        Anchor = anchored ? AnchorStyles.Left : AnchorStyles.None,
    };
}
