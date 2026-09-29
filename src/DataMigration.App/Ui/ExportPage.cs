using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;

namespace DataMigration.App.Ui;

/// <summary>④ ③で作った変換定義に従って出力する画面。件数照合と出力ファイルのハッシュを表示する。</summary>
internal sealed class ExportPage : UserControl
{
    private readonly AppServices _app;
    private readonly ComboBox _defs = Ui.Combo([], 260);
    private readonly ComboBox _versions = Ui.Combo([], 300);
    private readonly TextBox _folder = Ui.Text(420);
    private readonly TextBox _summary = Ui.Memo();
    private readonly ProgressBar _progress = new() { Width = 360, Height = 22, Margin = new Padding(3, 6, 3, 3) };
    private readonly Label _progressText = Ui.Label("");
    private readonly Label _srcCount = Big("—");
    private readonly Label _outCount = Big("—");
    private readonly Label _filtered = Big("—");
    private readonly Label _errCount = Big("—");
    private readonly Label _reconcile = Big("");
    private readonly ListView _files = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
    private readonly Button _run;
    private readonly Button _cancel;
    private CancellationTokenSource? _cts;
    private ExportResult? _last;
    private MappingDefinition? _def;
    private (int Version, long Id)? _ver;

    private static Label Big(string text) => new() { Text = text, AutoSize = true, Font = new Font("Yu Gothic UI", 15f, FontStyle.Bold), Margin = new Padding(3, 0, 12, 0) };

    public ExportPage(AppServices app)
    {
        _app = app;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);
        _run = Ui.Primary("④ 出力を実行", async (_, _) => await RunAsync());
        _cancel = Ui.Button("中止", (_, _) => _cts?.Cancel());
        _cancel.Enabled = false;
        _folder.Text = Directory.Exists(app.Settings.LastExportFolder) ? app.Settings.LastExportFolder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "データ移行ツール出力");

        var bar1 = Ui.Flow(Ui.Label("変換定義"), _defs, Ui.Label("版"), _versions, Ui.Button("一覧を更新", async (_, _) => await ReloadAsync()),
            Ui.Button("③ で開く", (_, _) => { if (_defs.SelectedItem is string n) _app.GoTo(AppServices.TabMapping, n); }));
        var bar2 = Ui.Flow(Ui.Label("出力先フォルダー"), _folder, Ui.Button("参照…", (_, _) => PickFolder()), _run, _cancel, _progress, _progressText);
        _defs.SelectedIndexChanged += async (_, _) => await LoadVersionsAsync();
        _versions.SelectedIndexChanged += async (_, _) => await LoadDefinitionAsync();

        var counts = new TableLayoutPanel { ColumnCount = 9, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(4) };
        counts.Controls.Add(Col("元の件数", _srcCount), 0, 0);
        counts.Controls.Add(Big("＝"), 1, 0);
        counts.Controls.Add(Col("出力件数", _outCount), 2, 0);
        counts.Controls.Add(Big("＋"), 3, 0);
        counts.Controls.Add(Col("条件・重複で除外", _filtered), 4, 0);
        counts.Controls.Add(Big("＋"), 5, 0);
        counts.Controls.Add(Col("エラー", _errCount), 6, 0);
        counts.Controls.Add(Col("件数照合", _reconcile), 8, 0);

        _files.Columns.Add("ファイル", 420);
        _files.Columns.Add("種類", 260);
        _files.Columns.Add("サイズ", 90, HorizontalAlignment.Right);
        _files.Columns.Add("件数", 90, HorizontalAlignment.Right);
        _files.Columns.Add("SHA-256", 460);
        _files.DoubleClick += (_, _) => { if (_files.SelectedItems.Count > 0) Ui.OpenPath((string)_files.SelectedItems[0].Tag!); };
        var fileButtons = Ui.Flow(
            Ui.Button("フォルダーを開く", (_, _) => { if (_last?.Files.Count > 0) Ui.SelectInExplorer(_last.Files[0].Path); }),
            Ui.Button("選んだファイルを開く", (_, _) => { if (_files.SelectedItems.Count > 0) Ui.OpenPath((string)_files.SelectedItems[0].Tag!); }),
            Ui.Button("エラーファイルを開く", (_, _) => { if (_last?.ErrorFile != null) Ui.OpenPath(_last.ErrorFile); }),
            Ui.Button("取込手順書を開く", (_, _) => { var g = _last?.Files.FirstOrDefault(f => f.Path.EndsWith("取込手順.html", StringComparison.Ordinal)); if (g != null) Ui.OpenPath(g.Path); }));

        var resultPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        resultPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        resultPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        resultPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        resultPanel.Controls.Add(counts, 0, 0);
        resultPanel.Controls.Add(_files, 0, 1);
        resultPanel.Controls.Add(fileButtons, 0, 2);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(Ui.Group("変換定義の内容", _summary));
        split.Panel2.Controls.Add(Ui.Group("出力結果", resultPanel));
        Ui.SplitRatio(split, 0.42);
        _summary.WordWrap = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(bar1, 0, 0);
        root.Controls.Add(bar2, 0, 1);
        root.Controls.Add(split, 0, 2);
        Controls.Add(root);
        _app.MappingsChanged += async () => await ReloadAsync();
    }

    private static Control Col(string caption, Label value)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        p.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = Color.DimGray });
        p.Controls.Add(value);
        return p;
    }

    internal async Task ReloadAsync(string? select = null)
    {
        try
        {
            var sel = select ?? _defs.SelectedItem as string;
            _defs.Items.Clear();
            foreach (var d in await _app.Mappings.ListAsync()) _defs.Items.Add(d.Name);
            if (sel != null && _defs.Items.Contains(sel)) _defs.SelectedItem = sel;
            else if (_defs.Items.Count > 0) _defs.SelectedIndex = 0;
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _summary.Text = "一覧を取得できません: " + ex.Message;
        }
    }

    private sealed record VersionItem(int Version, long Id, string Label)
    {
        public override string ToString() => Label;
    }

    private async Task LoadVersionsAsync()
    {
        _versions.Items.Clear();
        if (_defs.SelectedItem is not string name) return;
        var versions = await _app.Mappings.VersionsAsync(name);
        foreach (var v in versions) _versions.Items.Add(new VersionItem(v.Version, v.Id, $"第{v.Version}版{(v == versions[0] ? "（最新）" : "")} {v.SavedAt:yyyy/MM/dd HH:mm}{(string.IsNullOrEmpty(v.Comment) ? "" : "：" + v.Comment)}"));
        if (_versions.Items.Count > 0) _versions.SelectedIndex = 0;
    }

    private async Task LoadDefinitionAsync()
    {
        if (_defs.SelectedItem is not string name || _versions.SelectedItem is not VersionItem v) return;
        var r = await _app.Mappings.LoadAsync(name, v.Version);
        if (r == null) return;
        _def = r.Value.Definition;
        _ver = (v.Version, v.Id);
        var d = _def;
        var o = d.Output;
        var lines = new List<string>
        {
            $"定義名: {d.Name}（第{v.Version}版）　{d.Description}",
            $"元データ: {d.SourceTable}",
            $"出力形式: {TransformCatalog.FormatLabel(o.Format)}" + (o.Format is OutputFormat.SqlTable ? $" → {o.TargetTable}" : $"　文字コード: {o.Encoding}　ファイル名: {o.FileNameTemplate}"),
        };
        if (o.Format == OutputFormat.SharePointList) lines.Add($"SharePoint: {o.SharePointSiteUrl}　リスト: {o.TargetTable}");
        if (o.Format == OutputFormat.Dataverse) lines.Add($"Dataverse: {o.DataverseUrl}　テーブル: {o.TargetTable}（{o.DataversePrefix}_…）");
        if (d.Filters.Count > 0) lines.Add("抽出条件: " + string.Join(" かつ ", d.Filters.Select(f => $"{f.Column} {TransformCatalog.OperatorLabel(f.Operator)} {f.Value}")));
        if (d.OrderBy.Count > 0) lines.Add("並び順: " + string.Join(", ", d.OrderBy));
        lines.Add($"出力項目（{d.Fields.Count}）:");
        foreach (var f in d.Fields)
        {
            var src = f.SourceKind switch { SourceKind.Column => $"[{f.Source}]", SourceKind.Constant => $"固定値「{f.Source}」", SourceKind.Template => $"ひな形「{f.Source}」", SourceKind.RowNumber => "連番", _ => "出力日時" };
            var steps = f.Transforms.Count > 0 ? " → " + string.Join(" → ", f.Transforms.Select(TransformCatalog.Describe)) : "";
            lines.Add($"  {f.Name}（{TransformCatalog.TypeLabel(f.Type)}{(f.Length > 0 ? $"・{f.Length}" : "")}{(f.Required ? "・必須" : "")}） ← {src}{steps}");
        }
        _summary.Text = string.Join("\r\n", lines);
    }

    private void PickFolder()
    {
        using var d = new FolderBrowserDialog { SelectedPath = _folder.Text };
        if (d.ShowDialog(this) == DialogResult.OK) _folder.Text = d.SelectedPath;
    }

    private async Task RunAsync()
    {
        if (_def == null || _ver == null) { Ui.Info(this, "出力する変換定義を選んでください（③で保存した定義が表示されます）。"); return; }
        _cts = new CancellationTokenSource();
        _run.Enabled = false;
        _cancel.Enabled = true;
        _files.Items.Clear();
        _progress.Value = 0;
        var progress = new Progress<ExportProgress>(p =>
        {
            _progress.Value = (int)(p.Fraction * 100);
            _progressText.Text = $"{p.SourceRows:N0} / {p.TotalRows:N0} 行　出力 {p.OutputRows:N0}　エラー {p.ErrorRows:N0}　{p.Elapsed:mm\\:ss}";
        });
        try
        {
            _app.Settings.LastExportFolder = _folder.Text;
            try { _app.Settings.Save(); } catch (IOException) { }
            var def = _def;
            var ver = _ver.Value;
            var folder = _folder.Text;
            var ct = _cts.Token;
            var res = await Task.Run(() => _app.Export.RunAsync(new ExportRequest { Definition = def, MappingVersion = ver.Version, MappingVersionId = ver.Id, OutputFolder = folder }, progress, ct), ct);
            ShowResult(res, def);
            if (res.Status is ImportService.Status.Failed) Ui.Info(this, res.Message ?? "失敗しました", "出力に失敗しました");
        }
        catch (OperationCanceledException)
        {
            _progressText.Text = "中止しました";
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
        finally
        {
            _run.Enabled = true;
            _cancel.Enabled = false;
            _cts.Dispose();
            _cts = null;
            _app.RaiseHistoryChanged();
            _app.RaiseTablesChanged();
        }
    }

    private void ShowResult(ExportResult res, MappingDefinition def)
    {
        _last = res;
        _progress.Value = res.Status is ImportService.Status.Success or ImportService.Status.Warning ? 100 : _progress.Value;
        _progressText.Text = $"[{res.Status}] {res.Elapsed.TotalSeconds:F1} 秒　履歴ID {res.JobId}{(res.Message != null ? "　" + res.Message : "")}";
        _progressText.ForeColor = res.Status == ImportService.Status.Success ? Color.DarkGreen : res.Status == ImportService.Status.Warning ? Color.DarkOrange : Color.Firebrick;
        _srcCount.Text = res.SourceRows.ToString("N0");
        _outCount.Text = res.OutputRows.ToString("N0");
        _filtered.Text = (res.FilteredRows + res.DuplicateRows).ToString("N0");
        _errCount.Text = res.ErrorRows.ToString("N0");
        _errCount.ForeColor = res.ErrorRows > 0 ? Color.Firebrick : SystemColors.ControlText;
        bool ok = res.Reconciled(def.Output.ErrorRows);
        _reconcile.Text = ok ? "一致" : "不一致";
        _reconcile.ForeColor = ok ? Color.DarkGreen : Color.Firebrick;
        foreach (var f in res.Files)
        {
            var it = new ListViewItem([Path.GetFileName(f.Path), f.Kind, Ui.Size(f.Size), f.Kind == "データ" ? f.Rows.ToString("N0") : "", f.Sha256]) { Tag = f.Path };
            _files.Items.Add(it);
        }
        if (res.ErrorFile != null) _files.Items.Add(new ListViewItem([Path.GetFileName(res.ErrorFile), "変換エラーの一覧（元の行・理由・元の値）", Ui.Size(new FileInfo(res.ErrorFile).Length), res.ErrorRows.ToString("N0"), ""]) { Tag = res.ErrorFile, ForeColor = Color.Firebrick });
        if (res.OutputTarget.Length > 0 && def.Output.Format == OutputFormat.SqlTable)
            _files.Items.Add(new ListViewItem([res.OutputTarget, "SQL Server テーブル", "", res.OutputRows.ToString("N0"), ""]) { Tag = "" });
    }

    internal async Task SelectAsync(string name)
    {
        await ReloadAsync(name);
    }

    internal Task RunForShotsAsync() => RunAsync();
    internal void SetFolder(string folder) => _folder.Text = folder;
}
