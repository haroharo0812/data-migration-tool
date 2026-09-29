using System.Data;
using DataMigration.Core.Analysis;
using DataMigration.Core.Import;

namespace DataMigration.App.Ui;

/// <summary>② 取り込んだデータの構造を移行前提で解析する画面。</summary>
internal sealed class AnalysisPage : UserControl
{
    private readonly AppServices _app;
    private readonly ComboBox _table = Ui.Combo([], 300);
    private readonly RadioButton _all = new() { Text = "全件", Checked = true, AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly RadioButton _head = new() { Text = "先頭", AutoSize = true, Margin = new Padding(3, 6, 0, 3) };
    private readonly NumericUpDown _limit = Ui.Number(100, 100_000_000, 100_000, 110);
    private readonly ProgressBar _progress = new() { Width = 260, Height = 22, Margin = new Padding(3, 6, 3, 3) };
    private readonly Label _status = Ui.Label("");
    private readonly DataGridView _cols = Ui.Grid();
    private readonly TextBox _findings = Ui.Memo();
    private readonly TextBox _ddl = Ui.Memo();
    private readonly DataGridView _values = Ui.Grid();
    private readonly DataGridView _patterns = Ui.Grid();
    private readonly TextBox _colDetail = Ui.Memo();
    private readonly Button _run;
    private readonly Button _cancel;
    private CancellationTokenSource? _cts;
    private TableProfile? _profile;

    public AnalysisPage(AppServices app)
    {
        _app = app;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);
        _run = Ui.Primary("② 解析を実行", async (_, _) => await RunAsync());
        _cancel = Ui.Button("中止", (_, _) => _cts?.Cancel());
        _cancel.Enabled = false;

        var bar1 = Ui.Flow(Ui.Label("解析するテーブル"), _table, Ui.Button("一覧を更新", async (_, _) => await ReloadTablesAsync()),
            Ui.Label("　範囲"), _all, _head, _limit, Ui.Label("件"), _run, _cancel, _progress, _status);
        var bar2 = Ui.Flow(
            Ui.Button("③ この結果から変換定義を作る", (_, _) => { if (_profile != null) _app.GoTo(AppServices.TabMapping, new NewMappingRequest(_profile)); }),
            Ui.Button("解析結果を CSV に保存…", (_, _) => SaveCsv()),
            Ui.Button("テーブル案（DDL）をコピー", (_, _) => { if (_ddl.Text.Length > 0) Clipboard.SetText(_ddl.Text); }));

        BuildColumnsGrid();
        _cols.SelectionChanged += (_, _) => ShowColumnDetail();
        _cols.CellFormatting += FormatColumnCell;

        _values.Columns.Add(Ui.Col("値", 200));
        _values.Columns.Add(Ui.Col("件数", 90));
        _patterns.Columns.Add(Ui.Col("形（9=数字 A=英字 ｶ=半角カナ カ=かな 漢=漢字）", 280));
        _patterns.Columns.Add(Ui.Col("件数", 90));
        _values.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _patterns.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;

        var detailSplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        detailSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        detailSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        detailSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        detailSplit.Controls.Add(Ui.Group("選んだ列の詳細・注意事項", _colDetail), 0, 0);
        detailSplit.Controls.Add(Ui.Group("頻出値（コード値の候補）", _values), 1, 0);
        detailSplit.Controls.Add(Ui.Group("値の形（パターン）", _patterns), 2, 0);
        _colDetail.WordWrap = true;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(new TabPage("列の詳細") { Controls = { detailSplit } });
        tabs.TabPages.Add(new TabPage("所見（移行で気をつける点）") { Controls = { _findings } });
        tabs.TabPages.Add(new TabPage("移行先テーブル案（DDL）") { Controls = { _ddl } });
        _findings.WordWrap = true;

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(_cols);
        split.Panel2.Controls.Add(tabs);
        Ui.SplitRatio(split, 0.55);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(bar1, 0, 0);
        root.Controls.Add(bar2, 0, 1);
        root.Controls.Add(split, 0, 2);
        Controls.Add(root);

        _app.TablesChanged += async () => await ReloadTablesAsync();
    }

    private void BuildColumnsGrid()
    {
        (string H, int W)[] cols =
        [
            ("No", 40), ("列名", 150), ("推定型", 70), ("SQL型", 120), ("入力書式", 110), ("空の率", 70), ("ユニーク数", 90),
            ("文字数", 80), ("最大バイト(SJIS)", 110), ("最小値", 120), ("最大値", 120), ("キー候補", 70), ("コード値", 70), ("注意", 60), ("主な注意事項", 400),
        ];
        foreach (var (h, w) in cols) _cols.Columns.Add(Ui.Col(h, w));
        foreach (var i in new[] { 0, 5, 6, 8, 13 }) _cols.Columns[i].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        foreach (var i in new[] { 11, 12 }) _cols.Columns[i].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
    }

    internal async Task ReloadTablesAsync()
    {
        try
        {
            var current = _table.SelectedItem as TableInfo;
            var list = await _app.Import.ListTablesAsync();
            _table.Items.Clear();
            foreach (var t in list.Where(t => t.Schema == "stg").Concat(list.Where(t => t.Schema != "stg"))) _table.Items.Add(t);
            var again = _table.Items.Cast<TableInfo>().FirstOrDefault(t => t.FullName == current?.FullName);
            if (again != null) _table.SelectedItem = again;
            else if (_table.Items.Count > 0) _table.SelectedIndex = 0;
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _status.Text = "テーブル一覧を取得できません: " + ex.Message;
        }
    }

    internal void SelectTable(string fullName)
    {
        var t = _table.Items.Cast<TableInfo>().FirstOrDefault(x => x.FullName == fullName);
        if (t != null) _table.SelectedItem = t;
    }

    private async Task RunAsync()
    {
        if (_table.SelectedItem is not TableInfo t) { Ui.Info(this, "解析するテーブルを選んでください（先に①で取り込みます）。"); return; }
        _cts = new CancellationTokenSource();
        _run.Enabled = false;
        _cancel.Enabled = true;
        _status.Text = "解析中…";
        var ct = _cts.Token;
        long? limit = _head.Checked ? (long)_limit.Value : null;
        var progress = new Progress<AnalysisProgress>(p =>
        {
            _progress.Value = (int)(p.Fraction * 100);
            _status.Text = $"{p.Rows:N0} / {p.TotalRows:N0} 行　{p.Elapsed:mm\\:ss}";
        });
        try
        {
            var (profile, runId) = await Task.Run(() => _app.Analysis.AnalyzeTableAsync(t.FullName, limit, progress, ct), ct);
            _progress.Value = 100;
            Show(profile);
            _status.Text = $"完了: {profile.RowCount:N0} 行・{profile.Columns.Count} 列・{profile.ElapsedMs / 1000.0:F1} 秒（解析ID {runId}）";
            _app.RaiseHistoryChanged();
        }
        catch (OperationCanceledException)
        {
            _status.Text = "中止しました";
        }
        catch (Exception ex)
        {
            _status.Text = "失敗しました";
            Ui.Error(this, ex);
        }
        finally
        {
            _run.Enabled = true;
            _cancel.Enabled = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>解析結果を表示する（履歴から開いたときにも使う）。</summary>
    internal void Show(TableProfile p)
    {
        _profile = p;
        _cols.Rows.Clear();
        foreach (var c in p.Columns)
        {
            int i = _cols.Rows.Add(c.Ordinal, c.Name, c.KindLabel, c.SqlType, c.DateFormat, c.NullRate.ToString("P1"),
                (c.DistinctCapped ? "≧" : "") + c.DistinctCount.ToString("N0"), c.NonNullCount > 0 ? $"{c.MinLength}～{c.MaxLength}" : "",
                c.MaxBytesSjis, Cut(c.MinValue), Cut(c.MaxValue), c.IsKeyCandidate ? "○" : "", c.LooksLikeCode ? "○" : "", c.Notes.Count,
                string.Join(" ／ ", c.Notes));
            _cols.Rows[i].Tag = c;
        }
        _findings.Text = $"対象: {p.Source}　{p.RowCount:N0} 行{(p.SampleLimit.HasValue ? $"（先頭 {p.SampleLimit:N0} 件）" : "（全件）")}　解析日時: {p.AnalyzedAt:yyyy/MM/dd HH:mm:ss}\r\n\r\n"
                         + string.Join("\r\n", p.Findings.Select(f => "・" + f)) + "\r\n\r\n【列ごとの注意事項】\r\n"
                         + string.Join("\r\n", p.Columns.Where(c => c.Notes.Count > 0).Select(c => $"■ {c.Name}\r\n" + string.Join("\r\n", c.Notes.Select(n => "   - " + n))));
        _ddl.Text = p.SuggestedDdl.Replace("\n", "\r\n");
        if (_cols.Rows.Count > 0)
        {
            _cols.Rows[0].Selected = true;
            ShowColumnDetail();
        }
    }

    private static string? Cut(string? s) => s == null ? null : s.Length > 40 ? s[..40] + "…" : s.Replace("\r", "").Replace("\n", "↵");

    private void FormatColumnCell(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || _cols.Rows[e.RowIndex].Tag is not ColumnProfile c) return;
        if (e.ColumnIndex == 13 && c.Notes.Count > 0) e.CellStyle!.BackColor = Ui.WarnBack;
        if (e.ColumnIndex == 11 && c.IsKeyCandidate) e.CellStyle!.BackColor = Ui.OkBack;
        if (e.ColumnIndex == 2 && c.Kind == InferredKind.Empty) e.CellStyle!.ForeColor = Color.Gray;
        if (e.ColumnIndex == 14 && (c.NotSjisCount > 0 || c.VendorCharCount > 0)) e.CellStyle!.ForeColor = Color.Firebrick;
    }

    private void ShowColumnDetail()
    {
        if (_cols.SelectedRows.Count == 0 || _cols.SelectedRows[0].Tag is not ColumnProfile c) return;
        _values.Rows.Clear();
        foreach (var v in c.TopValues) _values.Rows.Add(Cut(v.Value), v.Count.ToString("N0"));
        _patterns.Rows.Clear();
        foreach (var v in c.TopPatterns) _patterns.Rows.Add(v.Value, v.Count.ToString("N0"));
        var lines = new List<string>
        {
            $"列: {c.Name}（{c.Ordinal} 列目）",
            $"推定型: {c.KindLabel}　SQL型: {c.SqlType}{(c.DateFormat != null ? $"　入力書式: {c.DateFormat}" : "")}",
            $"件数: {c.Total:N0}（空 {c.NullCount:N0}・{c.NullRate:P1}）　ユニーク: {(c.DistinctCapped ? "≧" : "")}{c.DistinctCount:N0}",
            $"文字数: {c.MinLength}～{c.MaxLength}　最大バイト: Shift_JIS {c.MaxBytesSjis} / UTF-8 {c.MaxBytesUtf8}",
            $"最小値: {Cut(c.MinValue)}　最大値: {Cut(c.MaxValue)}",
            $"値の例: {string.Join(" | ", c.Samples.Select(Cut))}",
        };
        if (c.DateFormatsMatched.Count > 1) lines.Add($"読めた日付書式: {string.Join(" / ", c.DateFormatsMatched)}");
        if (c.Kind == InferredKind.Decimal) lines.Add($"小数: 精度 {c.DecimalPrecision}・小数桁 {c.DecimalScale}");
        lines.Add("");
        lines.Add(c.Notes.Count == 0 ? "注意事項はありません。" : "注意事項:");
        lines.AddRange(c.Notes.Select(n => "・" + n));
        _colDetail.Text = string.Join("\r\n", lines);
    }

    private void SaveCsv()
    {
        if (_profile == null) return;
        using var d = new SaveFileDialog { Filter = "CSV（*.csv）|*.csv", FileName = $"解析結果_{_profile.Source}_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        AnalysisService.ExportCsv(_profile, d.FileName);
    }

    internal Task RunForShotsAsync() => RunAsync();
    internal TableProfile? Profile => _profile;
    internal void SelectColumn(string name)
    {
        foreach (DataGridViewRow r in _cols.Rows)
        {
            if (r.Tag is ColumnProfile c && c.Name == name)
            {
                _cols.ClearSelection();
                r.Selected = true;
                _cols.FirstDisplayedScrollingRowIndex = Math.Max(0, r.Index - 2);
                ShowColumnDetail();
                return;
            }
        }
    }
}
