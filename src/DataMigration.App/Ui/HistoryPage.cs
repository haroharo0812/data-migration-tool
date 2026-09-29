using System.Data;
using System.Text.Json;
using DataMigration.Core;
using DataMigration.Core.Analysis;
using DataMigration.Core.Data;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;

namespace DataMigration.App.Ui;

/// <summary>⑤ 取込・解析・定義保存・出力の履歴を検索し、詳細の確認・再利用をする画面。</summary>
internal sealed class HistoryPage : UserControl
{
    private readonly AppServices _app;
    private readonly ComboBox _kind = Ui.Combo(["すべて", "取込", "解析", "定義保存", "出力"], 100);
    private readonly DateTimePicker _from = new() { Width = 130, ShowCheckBox = true, Checked = false, Format = DateTimePickerFormat.Short, Margin = new Padding(3, 4, 3, 3) };
    private readonly DateTimePicker _to = new() { Width = 130, ShowCheckBox = true, Checked = false, Format = DateTimePickerFormat.Short, Margin = new Padding(3, 4, 3, 3) };
    private readonly TextBox _keyword = Ui.Text(180);
    private readonly DataGridView _list = Ui.Grid();
    private readonly DataGridView _detail = Ui.Grid();
    private readonly DataGridView _problems = Ui.Grid();
    private readonly Label _count = Ui.Label("");
    private readonly Button _reuse = Ui.Button("この履歴を使う");
    private List<HistoryEntry> _rows = [];

    public HistoryPage(AppServices app)
    {
        _app = app;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);
        _reuse.Click += async (_, _) => await ReuseAsync();
        var bar = Ui.Flow(Ui.Label("種別"), _kind, Ui.Label("期間"), _from, Ui.Label("～"), _to, Ui.Label("キーワード"), _keyword,
            Ui.Primary("検索", async (_, _) => await SearchAsync()), Ui.Button("一覧を CSV に保存…", (_, _) => SaveCsv()),
            Ui.Button("古い履歴を削除…", async (_, _) => await PurgeAsync()), _count);
        _keyword.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAsync(); } };

        (string H, int W)[] cols = [("日時", 150), ("種別", 70), ("ID", 60), ("状態", 70), ("対象", 260), ("内容", 420), ("件数", 90), ("問題", 70), ("所要(秒)", 80), ("実行者", 100)];
        foreach (var (h, w) in cols) _list.Columns.Add(Ui.Col(h, w));
        foreach (var i in new[] { 2, 6, 7, 8 }) _list.Columns[i].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _list.SelectionChanged += async (_, _) => await ShowDetailAsync();
        _list.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 3) return;
            e.CellStyle!.BackColor = Convert.ToString(e.Value) switch
            {
                ImportService.Status.Success => Ui.OkBack,
                ImportService.Status.Warning => Ui.WarnBack,
                ImportService.Status.Failed or ImportService.Status.Canceled => Ui.ErrorBack,
                _ => e.CellStyle.BackColor,
            };
        };
        _list.CellDoubleClick += async (_, _) => await ReuseAsync();

        var detailBar = Ui.Flow(_reuse, Ui.Button("値をコピー", (_, _) => CopyDetail()));
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(detailBar, 0, 0);
        left.Controls.Add(_detail, 0, 1);

        var bottom = new SplitContainer { Dock = DockStyle.Fill };
        bottom.Panel1.Controls.Add(Ui.Group("詳細", left));
        bottom.Panel2.Controls.Add(Ui.Group("問題・エラーの明細（先頭5,000件）", _problems));
        Ui.SplitRatio(bottom, 0.45);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(bottom);
        Ui.SplitRatio(split, 0.5);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(bar, 0, 0);
        root.Controls.Add(split, 0, 1);
        Controls.Add(root);
        _app.HistoryChanged += async () => await SearchAsync();
    }

    internal async Task SearchAsync()
    {
        try
        {
            _rows = await _app.History.SearchAsync(new HistoryFilter
            {
                Kind = _kind.SelectedIndex > 0 ? (string)_kind.SelectedItem! : null,
                From = _from.Checked ? _from.Value : null,
                To = _to.Checked ? _to.Value : null,
                Keyword = _keyword.Text,
            });
            _list.Rows.Clear();
            foreach (var h in _rows)
            {
                int i = _list.Rows.Add(h.At.ToString("yyyy/MM/dd HH:mm:ss"), h.Kind, h.Id, h.Status, h.Target, h.Detail,
                    h.Rows?.ToString("N0"), h.Problems?.ToString("N0"), h.ElapsedMs.HasValue ? (h.ElapsedMs.Value / 1000.0).ToString("F1") : "", h.UserName);
                _list.Rows[i].Tag = h;
            }
            _count.Text = $"{_rows.Count:N0} 件";
            if (_list.Rows.Count > 0)
            {
                _list.Rows[0].Selected = true;
                await ShowDetailAsync();
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _count.Text = "取得できません: " + ex.Message;
        }
    }

    private HistoryEntry? Selected => _list.SelectedRows.Count > 0 ? _list.SelectedRows[0].Tag as HistoryEntry : null;

    private async Task ShowDetailAsync()
    {
        if (Selected is not { } h) return;
        try
        {
            var (fields, problems) = await _app.History.DetailAsync(h.Kind, h.Id);
            var dt = new DataTable();
            dt.Columns.Add("項目");
            dt.Columns.Add("値");
            foreach (var kv in fields) dt.Rows.Add(kv.Key, kv.Value.Length > 500 ? kv.Value[..500] + "…" : kv.Value);
            Ui.Bind(_detail, dt, 600);
            if (problems != null) Ui.Bind(_problems, problems, 500);
            else { _problems.DataSource = null; _problems.Columns.Clear(); }
            _reuse.Text = h.Kind switch
            {
                "取込" => "同じファイル・設定を①に読み込む",
                "解析" => "この解析結果を②で表示",
                "定義保存" => "この版を③で開く",
                _ => "この時の定義を③で開く",
            };
            _reuse.Tag = h;
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _count.Text = ex.Message;
        }
    }

    private async Task ReuseAsync()
    {
        if (Selected is not { } h) return;
        try
        {
            switch (h.Kind)
            {
                case "取込":
                {
                    var job = await _app.History.ImportJobAsync(h.Id);
                    var json = await _app.History.ImportOptionsJsonAsync(h.Id);
                    if (job == null || json == null) return;
                    if (!File.Exists(job.Value.Path)) { Ui.Info(this, $"元のファイルがありません:\r\n{job.Value.Path}"); return; }
                    var opts = JsonSerializer.Deserialize<SourceOptions>(json, JsonDefaults.Options);
                    _app.GoTo(AppServices.TabImport, (job.Value.Path, opts));
                    break;
                }
                case "解析":
                {
                    var p = await _app.Analysis.LoadRunAsync(h.Id);
                    if (p != null) _app.GoTo(AppServices.TabAnalysis, p);
                    break;
                }
                case "定義保存":
                {
                    var r = await _app.Mappings.LoadVersionByIdAsync(h.Id);
                    if (r != null) _app.GoTo(AppServices.TabMapping, new OpenMappingRequest(r.Value.Definition, $"履歴から開いた {r.Value.Name} 第{r.Value.Version}版"));
                    break;
                }
                case "出力":
                {
                    var json = await _app.History.ExportDefinitionJsonAsync(h.Id);
                    if (json != null) _app.GoTo(AppServices.TabMapping, new OpenMappingRequest(MappingRepository.FromJson(json), $"出力履歴 #{h.Id} の時点の定義"));
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    private void CopyDetail()
    {
        if (_detail.Rows.Count == 0) return;
        var text = string.Join("\r\n", _detail.Rows.Cast<DataGridViewRow>().Select(r => $"{r.Cells[0].Value}\t{r.Cells[1].Value}"));
        Clipboard.SetText(text);
    }

    private void SaveCsv()
    {
        using var d = new SaveFileDialog { Filter = "CSV（*.csv）|*.csv", FileName = $"移行履歴_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        HistoryRepository.ExportCsv(_rows, d.FileName);
    }

    private async Task PurgeAsync()
    {
        using var f = new Form { Text = "古い履歴を削除", Width = 420, Height = 180, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent };
        var date = new DateTimePicker { Value = DateTime.Today.AddYears(-1), Format = DateTimePickerFormat.Short, Width = 140 };
        var ok = Ui.Primary("削除する");
        ok.DialogResult = DialogResult.OK;
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(10) };
        p.Controls.Add(Ui.Label("この日より前の取込・解析・出力の履歴を削除します（変換定義の版は残します）"));
        p.Controls.Add(date);
        p.Controls.Add(ok);
        f.Controls.Add(p);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        if (!Ui.Confirm(this, $"{date.Value:yyyy/MM/dd} より前の履歴を削除します。元に戻せません。よろしいですか。")) return;
        int n = await _app.History.PurgeAsync(date.Value.Date);
        Ui.Info(this, $"{n:N0} 件の履歴を削除しました。");
        await SearchAsync();
    }

    internal void SelectRow(int index)
    {
        if (index >= _list.Rows.Count) return;
        _list.ClearSelection();
        _list.Rows[index].Selected = true;
    }
}
