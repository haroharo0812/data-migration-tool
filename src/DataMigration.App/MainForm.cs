using DataMigration.App.Ui;
using DataMigration.Core.Analysis;
using DataMigration.Core.Data;
using DataMigration.Core.Import;

namespace DataMigration.App;

/// <summary>メイン画面。①取込 ②構造解析 ③変換定義 ④出力 ⑤履歴 のタブで構成する。</summary>
internal sealed class MainForm : Form
{
    private readonly AppServices _app;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(14, 5) };
    private readonly ToolStripStatusLabel _conn = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    internal ImportPage ImportPage { get; }
    internal AnalysisPage AnalysisPage { get; }
    internal MappingPage MappingPage { get; }
    internal ExportPage ExportPage { get; }
    internal HistoryPage HistoryPage { get; }
    internal TabControl Tabs => _tabs;

    public MainForm(AppServices app)
    {
        _app = app;
        Text = "データ移行ツール";
        Width = 1400;
        Height = 900;
        MinimumSize = new Size(1100, 700);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (ArgumentException) { }

        ImportPage = new ImportPage(app);
        AnalysisPage = new AnalysisPage(app);
        MappingPage = new MappingPage(app);
        ExportPage = new ExportPage(app);
        HistoryPage = new HistoryPage(app);
        AddTab("① 取込", ImportPage);
        AddTab("② 構造解析", AnalysisPage);
        AddTab("③ 変換定義", MappingPage);
        AddTab("④ 出力", ExportPage);
        AddTab("⑤ 履歴", HistoryPage);
        _tabs.Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
        foreach (TabPage p in _tabs.TabPages) p.Controls[0].Font = new Font("Yu Gothic UI", 9f);

        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("ファイル(&F)");
        file.DropDownItems.Add("接続設定…", null, (_, _) => EditConnection());
        file.DropDownItems.Add("取込テーブルの管理…", null, (_, _) => { using var d = new TablesDialog(_app); d.ShowDialog(this); });
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("終了", null, (_, _) => Close());
        var help = new ToolStripMenuItem("ヘルプ(&H)");
        help.DropDownItems.Add("使い方", null, (_, _) => Ui.Ui.Info(this, HelpText, "使い方"));
        menu.Items.Add(file);
        menu.Items.Add(help);
        MainMenuStrip = menu;

        var status = new StatusStrip();
        status.Items.Add(_conn);
        Controls.Add(_tabs);
        Controls.Add(status);
        Controls.Add(menu);

        _app.Navigate += OnNavigate;
        _tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (_tabs.SelectedIndex == AppServices.TabHistory) await HistoryPage.SearchAsync();
        };
        FormClosing += (_, e) =>
        {
            if (MappingPage.IsDirty && !Ui.Ui.Confirm(this, "変換定義に保存していない変更があります。終了してよろしいですか。")) e.Cancel = true;
        };
        Shown += async (_, _) => await InitAsync();
    }

    private void AddTab(string text, Control page)
    {
        var tp = new TabPage(text) { UseVisualStyleBackColor = true };
        tp.Controls.Add(page);
        _tabs.TabPages.Add(tp);
    }

    internal async Task InitAsync()
    {
        _conn.Text = "接続しています…";
        try
        {
            await _app.Db.EnsureDatabaseAsync();
            _conn.Text = "接続先: " + await _app.Db.TestAsync() + "　　設定: " + AppSettings.UserSettingsPath;
            await AnalysisPage.ReloadTablesAsync();
            await MappingPage.ReloadListsAsync();
            await ExportPage.ReloadAsync();
        }
        catch (Exception ex)
        {
            _conn.Text = "接続できません";
            Ui.Ui.Error(this, ex, "SQL Server に接続できません（ファイル → 接続設定 で変更できます）");
        }
    }

    private void EditConnection()
    {
        using var d = new ConnectionDialog(_app.Settings.ConnectionString);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _app.Settings.ConnectionString = d.ConnectionString;
        _app.Settings.Save();
        Ui.Ui.Info(this, "接続先を保存しました。ツールを再起動すると新しい接続先を使います。");
    }

    private async void OnNavigate(int tab, object? arg)
    {
        try
        {
            _tabs.SelectedIndex = tab;
            switch (arg)
            {
                case NewMappingRequest r: MappingPage.CreateFromProfile(r.Profile); break;
                case OpenMappingRequest r: MappingPage.OpenDefinition(r.Definition, r.Note); break;
                case TableProfile p: AnalysisPage.Show(p); break;
                case string s when tab == AppServices.TabAnalysis: await AnalysisPage.ReloadTablesAsync(); AnalysisPage.SelectTable(s); break;
                case string s when tab == AppServices.TabMapping: await MappingPage.OpenByNameAsync(s); break;
                case string s when tab == AppServices.TabExport: await ExportPage.SelectAsync(s); break;
                case ValueTuple<string, SourceOptions?> f: ImportPage.AddFiles([f.Item1], f.Item2); break;
            }
        }
        catch (Exception ex)
        {
            Ui.Ui.Error(this, ex);
        }
    }

    private const string HelpText = """
        ① 取込：他システムの CSV・TSV・固定長ファイルを SQL Server の stg スキーマへ一括で入れます。
            文字コード（Shift_JIS・UTF-8・EUC-JP・UTF-16）は自動判定。列数の過不足は履歴に残して取り込みます。
        ② 構造解析：取り込んだテーブルを全件なめ、型・桁・空の率・一意性・日付書式・文字の問題（機種依存文字・
            Shift_JIS に無い文字・半角カナ・前後の空白）を列ごとに出します。移行先テーブル案（DDL）も作ります。
        ③ 変換定義：移行先の項目ごとに、元の列・変換（トリム・全角半角・日付書式・和暦・コード変換表など）・型・
            桁を決めます。出力形式（CSV・固定長・JSON・XML・SQL・SharePoint リスト・Dataverse）もここで選びます。
            保存するたびに新しい版として残ります。
        ④ 出力：保存した版で出力します。元の件数＝出力＋除外＋エラー の照合と、出力ファイルの SHA-256 を記録します。
            SharePoint・Dataverse を選ぶと、CSV と取込用 PowerShell スクリプト・列一覧・手順書を作ります。
        ⑤ 履歴：取込・解析・定義保存・出力の履歴を検索し、同じ設定での再実行や過去の版の読込ができます。
        """;
}
