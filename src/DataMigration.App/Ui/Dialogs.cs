using DataMigration.Core.Data;
using DataMigration.Core.Import;
using Microsoft.Data.SqlClient;

namespace DataMigration.App.Ui;

/// <summary>接続先（SQL Server）の設定。</summary>
internal sealed class ConnectionDialog : Form
{
    private readonly TextBox _server = Ui.Text(280);
    private readonly TextBox _database = Ui.Text(280);
    private readonly CheckBox _windowsAuth = new() { Text = "Windows 認証", Checked = true, AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly TextBox _user = Ui.Text(180);
    private readonly TextBox _password = new() { Width = 180, UseSystemPasswordChar = true, Margin = new Padding(3, 4, 3, 3) };
    private readonly Label _result = new() { AutoSize = false, Width = 520, Height = 40 };

    public string ConnectionString { get; private set; }

    public ConnectionDialog(string connectionString)
    {
        ConnectionString = connectionString;
        Text = "接続設定（SQL Server）";
        Width = 580;
        Height = 330;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;

        var b = new SqlConnectionStringBuilder(connectionString);
        _server.Text = b.DataSource;
        _database.Text = b.InitialCatalog;
        _windowsAuth.Checked = b.IntegratedSecurity;
        _user.Text = b.UserID;
        _password.Text = b.Password;
        _windowsAuth.CheckedChanged += (_, _) => _user.Enabled = _password.Enabled = !_windowsAuth.Checked;
        _user.Enabled = _password.Enabled = !_windowsAuth.Checked;

        var form = Ui.Form(("サーバー", _server), ("データベース", _database), ("", _windowsAuth), ("ユーザー", _user), ("パスワード", _password));
        var ok = Ui.Primary("保存");
        ok.Click += (_, _) => { ConnectionString = Build(); DialogResult = DialogResult.OK; };
        var test = Ui.Button("接続テスト", async (_, _) => await TestAsync());
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(10) };
        p.Controls.Add(form);
        p.Controls.Add(Ui.Label("データベースが無ければ保存後に自動で作成します（管理用の dm・取込用の stg スキーマ）。"));
        p.Controls.Add(Ui.Flow(test, ok, cancel));
        p.Controls.Add(_result);
        Controls.Add(p);
        CancelButton = cancel;
    }

    private string Build()
    {
        var b = new SqlConnectionStringBuilder(ConnectionString)
        {
            DataSource = _server.Text.Trim(),
            InitialCatalog = _database.Text.Trim(),
            IntegratedSecurity = _windowsAuth.Checked,
        };
        if (_windowsAuth.Checked) { b.Remove("User ID"); b.Remove("Password"); }
        else { b.UserID = _user.Text; b.Password = _password.Text; }
        return b.ConnectionString;
    }

    private async Task TestAsync()
    {
        _result.Text = "接続しています…";
        _result.ForeColor = SystemColors.ControlText;
        try
        {
            var b = new SqlConnectionStringBuilder(Build()) { InitialCatalog = "master" };
            var info = await new SqlDb(b.ConnectionString).TestAsync();
            _result.Text = "接続できました: " + info;
            _result.ForeColor = Color.DarkGreen;
        }
        catch (SqlException ex)
        {
            _result.Text = "接続できません: " + ex.Message;
            _result.ForeColor = Color.Firebrick;
        }
    }
}

/// <summary>取込テーブル・出力テーブルの一覧と削除。</summary>
internal sealed class TablesDialog : Form
{
    private readonly AppServices _app;
    private readonly DataGridView _grid = Ui.Grid();

    public TablesDialog(AppServices app)
    {
        _app = app;
        Text = "取込テーブルの管理";
        Width = 760;
        Height = 480;
        StartPosition = FormStartPosition.CenterParent;
        _grid.Columns.Add(Ui.Col("スキーマ", 70));
        _grid.Columns.Add(Ui.Col("テーブル", 260));
        _grid.Columns.Add(Ui.Col("行数", 110));
        _grid.Columns.Add(Ui.Col("列数", 60));
        _grid.Columns.Add(Ui.Col("作成日時", 150));
        _grid.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _grid.MultiSelect = true;
        var bar = Ui.Flow(
            Ui.Button("② で解析", (_, _) => { if (Selected().FirstOrDefault() is { } t) { _app.GoTo(AppServices.TabAnalysis, t.FullName); Close(); } }),
            Ui.Button("選んだテーブルを削除", async (_, _) => await DropAsync()),
            Ui.Button("閉じる", (_, _) => Close()));
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(_grid, 0, 0);
        root.Controls.Add(bar, 0, 1);
        Controls.Add(root);
        Shown += async (_, _) => await LoadAsync();
    }

    private IEnumerable<TableInfo> Selected() => _grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<TableInfo>();

    private async Task LoadAsync()
    {
        _grid.Rows.Clear();
        foreach (var t in await _app.Import.ListTablesAsync())
        {
            int i = _grid.Rows.Add(t.Schema, t.Name, t.Rows.ToString("N0"), t.Columns, t.CreatedAt.ToString("yyyy/MM/dd HH:mm"));
            _grid.Rows[i].Tag = t;
        }
    }

    private async Task DropAsync()
    {
        var list = Selected().ToList();
        if (list.Count == 0) return;
        if (!Ui.Confirm(this, $"次のテーブルを削除します。元に戻せません。\r\n{string.Join("\r\n", list.Select(t => t.FullName))}")) return;
        try
        {
            foreach (var t in list) await _app.Import.DropTableAsync(t.FullName);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
        await LoadAsync();
        _app.RaiseTablesChanged();
    }
}
