using System.Data;
using System.Text.Json;
using DataMigration.Core;
using DataMigration.Core.Import;
using DataMigration.Core.Text;

namespace DataMigration.App.Ui;

/// <summary>① 他システムの CSV・固定長ファイルを SQL Server に一括取込する画面。</summary>
internal sealed class ImportPage : UserControl
{
    private sealed class FileItem
    {
        public required string Path { get; init; }
        public SourceOptions Options { get; set; } = new();
        public string Table { get; set; } = "";
        public LoadMode Mode { get; set; } = LoadMode.Recreate;
        public string Status { get; set; } = "未取込";
        public override string ToString() => $"{System.IO.Path.GetFileName(Path)}  →  stg.{Table}  [{Status}]";
    }

    private readonly AppServices _app;
    private readonly ListBox _files = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    private readonly ComboBox _format = Ui.Combo(["区切り文字（CSV・TSV など）", "固定長（バイト位置）"], 220);
    private readonly ComboBox _encoding = Ui.Combo(TextEncodings.InputNames, 140);
    private readonly ComboBox _delimiter = Ui.Combo(["カンマ ( , )", "タブ", "パイプ ( | )", "セミコロン ( ; )"], 140, editable: true);
    private readonly ComboBox _quote = Ui.Combo(["\" （二重引用符）", "' （単引用符）", "なし"], 140);
    private readonly CheckBox _header = new() { Text = "先頭行は項目名", Checked = true, AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly NumericUpDown _skip = Ui.Number(0, 1000, 0, 70);
    private readonly CheckBox _trim = new() { Text = "前後の空白を除去", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly CheckBox _emptyNull = new() { Text = "空の項目は NULL", Checked = true, AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly NumericUpDown _recordLength = Ui.Number(0, 100000, 0, 80);
    private readonly TextBox _table = Ui.Text(220);
    private readonly ComboBox _mode = Ui.Combo(["作り直す（既存を削除）", "追記"], 180);
    private readonly NumericUpDown _batch = Ui.Number(1000, 1_000_000, 10000, 100);
    private readonly DataGridView _layout = Ui.Grid(readOnly: false);
    private readonly Panel _layoutPanel = new() { Dock = DockStyle.Fill };
    private readonly DataGridView _preview = Ui.Grid();
    private readonly Label _previewInfo = Ui.Label("ファイルを追加してください");
    private readonly ProgressBar _progress = new() { Width = 360, Height = 22, Margin = new Padding(3, 6, 3, 3) };
    private readonly Label _progressText = Ui.Label("");
    private readonly TextBox _log = Ui.Memo();
    private readonly Button _run;
    private readonly Button _cancel;
    private CancellationTokenSource? _cts;
    private bool _loading;

    public ImportPage(AppServices app)
    {
        _app = app;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);
        _run = Ui.Primary("① 取込を実行", async (_, _) => await RunAsync());
        _cancel = Ui.Button("中止", (_, _) => _cts?.Cancel());
        _cancel.Enabled = false;

        // --- 左: ファイル一覧
        var fileButtons = Ui.Flow(
            Ui.Button("ファイルを追加…", (_, _) => AddFilesDialog()),
            Ui.Button("一覧から外す", (_, _) => RemoveSelected()),
            Ui.Button("サンプルを作成…", (_, _) => CreateSamples()));
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(Ui.Label("取り込むファイル（ドラッグ＆ドロップ可・複数可）", true), 0, 0);
        left.Controls.Add(_files, 0, 1);
        left.Controls.Add(fileButtons, 0, 2);
        AllowDrop = true;
        _files.AllowDrop = true;
        DragEnter += OnDragEnter;
        _files.DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        _files.DragDrop += OnDragDrop;
        _files.SelectedIndexChanged += (_, _) => LoadSelected();

        // --- 右: 読込設定
        var opts = Ui.Form(
            ("形式", _format),
            ("文字コード", _encoding),
            ("区切り文字", _delimiter),
            ("囲み文字", _quote),
            ("読み飛ばす行数", Ui.Flow(_skip, Ui.Label("行（表題行など）"))),
            ("", Ui.Flow(_header, _trim, _emptyNull)),
            ("取込先テーブル", Ui.Flow(Ui.Label("stg."), _table)),
            ("既にあるとき", _mode),
            ("一度に送る件数", _batch));
        _layout.Columns.Add(Ui.Col("項目名", 150));
        _layout.Columns.Add(Ui.Col("開始位置(バイト)", 110));
        _layout.Columns.Add(Ui.Col("長さ(バイト)", 100));
        _layout.AllowUserToAddRows = true;
        _layout.AllowUserToDeleteRows = true;
        var layoutTop = Ui.Flow(Ui.Label("開始位置は1始まり。改行なしの1レコード長"), _recordLength, Ui.Label("バイト（0=改行区切り）"),
            Ui.Button("定義を読込…", (_, _) => LoadLayout()), Ui.Button("定義を保存…", (_, _) => SaveLayout()));
        var lp = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        lp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        lp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        lp.Controls.Add(layoutTop, 0, 0);
        lp.Controls.Add(_layout, 0, 1);
        _layoutPanel.Controls.Add(lp);

        // 読込設定の右に固定長の項目定義を並べる（固定長のときだけ表示）
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 500));
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var settingsGroup = Ui.AutoGroup("読込設定（選んだファイルごと）", opts);
        settingsGroup.Dock = DockStyle.Fill;
        right.Controls.Add(settingsGroup, 0, 0);
        right.Controls.Add(Ui.Group("固定長の項目定義", _layoutPanel), 1, 0);
        opts.Dock = DockStyle.Top;

        var topSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        topSplit.Panel1.Controls.Add(left);
        topSplit.Panel2.Controls.Add(right);
        Ui.SplitRatio(topSplit, 0.38);

        // --- 下: プレビューと実行
        var previewPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        previewPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        previewPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        previewPanel.Controls.Add(Ui.Flow(Ui.Label("プレビュー（先頭100件）", true), _previewInfo, Ui.Button("再読込", (_, _) => RefreshPreview())), 0, 0);
        previewPanel.Controls.Add(_preview, 0, 1);

        var runBar = Ui.Flow(_run, _cancel, _progress, _progressText);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        bottom.Controls.Add(previewPanel, 0, 0);
        bottom.Controls.Add(runBar, 0, 1);
        bottom.Controls.Add(_log, 0, 2);

        var main = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        main.Panel1.Controls.Add(topSplit);
        main.Panel2.Controls.Add(bottom);
        Ui.SplitRatio(main, 0.45);
        Controls.Add(main);

        foreach (var c in new Control[] { _format, _encoding, _delimiter, _quote, _header, _skip, _trim, _emptyNull, _recordLength, _table, _mode })
        {
            switch (c)
            {
                case ComboBox cb: cb.SelectedIndexChanged += (_, _) => OptionsChanged(); cb.TextChanged += (_, _) => OptionsChanged(); break;
                case CheckBox ch: ch.CheckedChanged += (_, _) => OptionsChanged(); break;
                case NumericUpDown n: n.ValueChanged += (_, _) => OptionsChanged(); break;
                case TextBox t: t.TextChanged += (_, _) => OptionsChanged(previewToo: false); break;
            }
        }
        _layout.CellEndEdit += (_, _) => OptionsChanged();
        _layout.UserDeletedRow += (_, _) => OptionsChanged();
        _batch.Value = Math.Clamp(app.Settings.BatchSize, 1000, 1_000_000);
        UpdateLayoutVisibility();
    }

    private void OnDragEnter(object? s, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
    }

    private void OnDragDrop(object? s, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths.Where(File.Exists));
    }

    private void AddFilesDialog()
    {
        using var d = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "テキスト（*.csv;*.tsv;*.txt;*.dat;*.prn）|*.csv;*.tsv;*.txt;*.dat;*.prn|すべてのファイル|*.*",
            InitialDirectory = Directory.Exists(_app.Settings.LastImportFolder) ? _app.Settings.LastImportFolder : "",
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _app.Settings.LastImportFolder = Path.GetDirectoryName(d.FileNames[0]) ?? "";
        TrySaveSettings();
        AddFiles(d.FileNames);
    }

    /// <summary>ファイルを一覧に加える（外から呼ぶ用）。固定長の定義を渡すとその設定で読む。</summary>
    internal void AddFiles(IEnumerable<string> paths, SourceOptions? options = null)
    {
        FileItem? last = null;
        foreach (var p in paths)
        {
            if (_files.Items.Cast<FileItem>().Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;
            var item = new FileItem { Path = p, Options = options?.Clone() ?? SourceOptions.ForFile(p), Table = ColumnNames.TableNameFromFile(p) };
            _files.Items.Add(item);
            last = item;
        }
        if (last != null) _files.SelectedItem = last;
    }

    private void RemoveSelected()
    {
        if (_files.SelectedItem != null) _files.Items.Remove(_files.SelectedItem);
        if (_files.Items.Count == 0) { _preview.DataSource = null; _previewInfo.Text = "ファイルを追加してください"; }
    }

    private void CreateSamples()
    {
        using var d = new FolderBrowserDialog { Description = "サンプルファイル（旧販売管理システムの出力を模したもの）を作るフォルダー" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var gen = Core.Samples.SampleDataGenerator.Generate(d.SelectedPath, 2000, 100_000);
        foreach (var g in gen) AddFiles([g.Path], g.Options);
        Log($"サンプルを作成しました: {string.Join("、", gen.Select(g => $"{Path.GetFileName(g.Path)}（{g.Rows:N0}行）"))}");
    }

    private FileItem? Current => _files.SelectedItem as FileItem;

    private void LoadSelected()
    {
        var f = Current;
        if (f == null) return;
        _loading = true;
        try
        {
            var o = f.Options;
            _format.SelectedIndex = o.Format == SourceFormat.FixedWidth ? 1 : 0;
            _encoding.SelectedItem = o.Encoding;
            _delimiter.Text = o.Delimiter switch { "," => "カンマ ( , )", "\t" => "タブ", "|" => "パイプ ( | )", ";" => "セミコロン ( ; )", _ => o.Delimiter };
            _quote.SelectedIndex = o.Quote switch { "\"" => 0, "'" => 1, _ => 2 };
            _header.Checked = o.HasHeader;
            _skip.Value = o.SkipLines;
            _trim.Checked = o.TrimValues;
            _emptyNull.Checked = o.EmptyAsNull;
            _recordLength.Value = o.RecordLength;
            _table.Text = f.Table;
            _mode.SelectedIndex = f.Mode == LoadMode.Append ? 1 : 0;
            _layout.Rows.Clear();
            foreach (var fd in o.FixedFields) _layout.Rows.Add(fd.Name, fd.Start, fd.Length);
        }
        finally
        {
            _loading = false;
        }
        UpdateLayoutVisibility();
        RefreshPreview();
    }

    private void OptionsChanged(bool previewToo = true)
    {
        if (_loading || Current is not { } f) return;
        var o = f.Options;
        o.Format = _format.SelectedIndex == 1 ? SourceFormat.FixedWidth : SourceFormat.Delimited;
        o.Encoding = _encoding.SelectedItem as string ?? TextEncodings.Auto;
        o.Delimiter = _delimiter.Text switch
        {
            "カンマ ( , )" => ",",
            "タブ" => "\t",
            "パイプ ( | )" => "|",
            "セミコロン ( ; )" => ";",
            var s => s,
        };
        o.Quote = _quote.SelectedIndex switch { 0 => "\"", 1 => "'", _ => "" };
        o.HasHeader = _header.Checked;
        o.SkipLines = (int)_skip.Value;
        o.TrimValues = _trim.Checked;
        o.EmptyAsNull = _emptyNull.Checked;
        o.RecordLength = (int)_recordLength.Value;
        o.FixedFields = ReadLayoutGrid();
        f.Table = _table.Text.Trim();
        f.Mode = _mode.SelectedIndex == 1 ? LoadMode.Append : LoadMode.Recreate;
        _files.Items[_files.SelectedIndex] = f; // 表示を更新
        UpdateLayoutVisibility();
        if (previewToo) RefreshPreview();
    }

    private List<FixedFieldDef> ReadLayoutGrid()
    {
        var list = new List<FixedFieldDef>();
        foreach (DataGridViewRow r in _layout.Rows)
        {
            if (r.IsNewRow) continue;
            var name = Convert.ToString(r.Cells[0].Value)?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (!int.TryParse(Convert.ToString(r.Cells[1].Value), out var st) || !int.TryParse(Convert.ToString(r.Cells[2].Value), out var len)) continue;
            list.Add(new FixedFieldDef { Name = name, Start = st, Length = len });
        }
        return list;
    }

    private void UpdateLayoutVisibility()
    {
        bool fixedWidth = _format.SelectedIndex == 1;
        _layoutPanel.Parent!.Visible = fixedWidth;
        _delimiter.Enabled = _quote.Enabled = !fixedWidth;
    }

    private void RefreshPreview()
    {
        var f = Current;
        if (f == null) return;
        try
        {
            if (f.Options.Format == SourceFormat.FixedWidth && f.Options.FixedFields.Count == 0)
            {
                _preview.DataSource = null;
                _previewInfo.Text = "固定長の項目定義を入力してください";
                return;
            }
            var (cols, rows, enc, issues) = RecordSource.Preview(f.Path, f.Options, 100);
            var dt = new DataTable();
            dt.Columns.Add("行", typeof(int));
            foreach (var c in cols) dt.Columns.Add(c, typeof(string));
            int i = 0;
            foreach (var r in rows)
            {
                var vals = new object?[cols.Count + 1];
                vals[0] = ++i;
                for (int k = 0; k < cols.Count; k++) vals[k + 1] = k < r.Length ? r[k] : null;
                dt.Rows.Add(vals);
            }
            Ui.Bind(_preview, dt, 220);
            var size = new FileInfo(f.Path).Length;
            _previewInfo.Text = $"文字コード: {enc}{(f.Options.Encoding == TextEncodings.Auto ? "（自動判定）" : "")}　列数: {cols.Count}　サイズ: {Ui.Size(size)}"
                                + (issues.Count > 0 ? $"　注意: {issues[0]}{(issues.Count > 1 ? $" ほか{issues.Count - 1}件" : "")}" : "");
            _previewInfo.ForeColor = issues.Count > 0 ? Color.DarkOrange : SystemColors.ControlText;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            _preview.DataSource = null;
            _previewInfo.Text = "読めません: " + ex.Message;
            _previewInfo.ForeColor = Color.Firebrick;
        }
    }

    private async Task RunAsync()
    {
        var items = _files.Items.Cast<FileItem>().ToList();
        if (items.Count == 0) { Ui.Info(this, "取り込むファイルを追加してください。"); return; }
        var bad = items.Where(i => string.IsNullOrWhiteSpace(i.Table)).ToList();
        if (bad.Count > 0) { Ui.Info(this, "取込先テーブル名が空のファイルがあります。"); return; }
        _cts = new CancellationTokenSource();
        _run.Enabled = false;
        _cancel.Enabled = true;
        try
        {
            foreach (var item in items)
            {
                if (_cts.IsCancellationRequested) break;
                Log($"開始: {Path.GetFileName(item.Path)} → stg.{item.Table}（{(item.Mode == LoadMode.Append ? "追記" : "作り直す")}）");
                item.Status = "取込中";
                RefreshItem(item);
                var progress = new Progress<ImportProgress>(p =>
                {
                    _progress.Value = (int)(p.Fraction * 1000 / 10);
                    _progressText.Text = $"{p.Rows:N0} 行　{p.RowsPerSecond:N0} 行/秒　{p.Elapsed:mm\\:ss}";
                });
                _progress.Value = 0;
                var res = await _app.Import.RunAsync(new ImportRequest
                {
                    FilePath = item.Path,
                    Options = item.Options.Clone(),
                    TargetTable = item.Table,
                    Mode = item.Mode,
                    BatchSize = (int)_batch.Value,
                }, progress, _cts.Token);
                item.Status = res.Status;
                RefreshItem(item);
                _progress.Value = res.Status is ImportService.Status.Success or ImportService.Status.Warning ? 100 : _progress.Value;
                Log($"[{res.Status}] {res.TargetTable}: {res.Rows:N0} 行・{res.Columns} 列・問題 {res.Issues:N0} 件・{res.EncodingName}・{res.Elapsed.TotalSeconds:F1} 秒（{res.Rows / Math.Max(0.001, res.Elapsed.TotalSeconds):N0} 行/秒）");
                Log($"    SHA-256 {res.Sha256}　履歴ID {res.JobId}");
                if (res.Message != null) Log("    " + res.Message);
            }
            _app.Settings.BatchSize = (int)_batch.Value;
            TrySaveSettings();
        }
        catch (Exception ex)
        {
            Log("エラー: " + ex.Message);
            Ui.Error(this, ex);
        }
        finally
        {
            _run.Enabled = true;
            _cancel.Enabled = false;
            _cts.Dispose();
            _cts = null;
            _app.RaiseTablesChanged();
            _app.RaiseHistoryChanged();
        }
    }

    private void RefreshItem(FileItem item)
    {
        int i = _files.Items.IndexOf(item);
        if (i >= 0) _files.Items[i] = item;
    }

    private void Log(string s) => _log.AppendText($"{DateTime.Now:HH:mm:ss} {s}{Environment.NewLine}");

    private void LoadLayout()
    {
        using var d = new OpenFileDialog { Filter = "固定長定義（*.json）|*.json" };
        if (d.ShowDialog(this) != DialogResult.OK || Current is not { } f) return;
        try
        {
            f.Options = JsonSerializer.Deserialize<SourceOptions>(File.ReadAllText(d.FileName), JsonDefaults.Options) ?? f.Options;
            LoadSelected();
        }
        catch (JsonException ex)
        {
            Ui.Error(this, ex);
        }
    }

    private void SaveLayout()
    {
        if (Current is not { } f) return;
        using var d = new SaveFileDialog { Filter = "固定長定義（*.json）|*.json", FileName = Path.GetFileNameWithoutExtension(f.Path) + "_layout.json" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(d.FileName, JsonSerializer.Serialize(f.Options, JsonDefaults.Options));
    }

    private void TrySaveSettings()
    {
        try { _app.Settings.Save(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>画面撮影・自動操作用。</summary>
    internal Task RunForShotsAsync() => RunAsync();
    internal void SelectFile(int index) { if (index < _files.Items.Count) _files.SelectedIndex = index; }
    internal string LogText => _log.Text;
}
