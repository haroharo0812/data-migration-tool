using System.Data;
using DataMigration.Core.Analysis;
using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;

namespace DataMigration.App.Ui;

/// <summary>③ 移行先がインポートできる形式への変換を GUI で定義する画面。</summary>
internal sealed class MappingPage : UserControl
{
    private readonly AppServices _app;
    private MappingDefinition _def = NewDefinition();
    private int? _version;
    private List<string> _sourceColumns = [];
    private TableProfile? _profile;
    private bool _loading;
    private bool _dirty;
    private readonly List<Action> _loaders = [];

    // 上部
    private readonly ComboBox _defs = Ui.Combo([], 240);
    private readonly ComboBox _versions = Ui.Combo([], 260);
    private readonly TextBox _name = Ui.Text(240);
    private readonly ComboBox _source = Ui.Combo([], 260);
    private readonly TextBox _desc = Ui.Text(420);
    private readonly Label _state = Ui.Label("");

    // 項目
    private readonly DataGridView _fields = Ui.Grid(readOnly: false);
    private readonly ComboBox _pickColumn = Ui.Combo([], 200);
    private readonly ListBox _steps = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly ComboBox _stepKind = Ui.Combo(TransformCatalog.All.Select(i => i.Label), 200);
    private readonly Label _arg1Label = Ui.Label("引数1");
    private readonly Label _arg2Label = Ui.Label("引数2");
    private readonly TextBox _arg1 = Ui.Text(140);
    private readonly TextBox _arg2 = Ui.Text(140);
    private readonly Label _stepHelp = new() { AutoSize = false, Height = 34, Dock = DockStyle.Fill, ForeColor = Color.DimGray };
    private readonly TextBox _default = Ui.Text(140);
    private readonly ComboBox _overflow = Ui.Combo(["エラーにする", "切り詰める"], 120);
    private readonly ComboBox _align = Ui.Combo(["左寄せ", "右寄せ"], 90);
    private readonly TextBox _pad = Ui.Text(40);
    private readonly NumericUpDown _scale = Ui.Number(0, 18, 0, 60);
    private readonly CheckBox _asChoice = new() { Text = "SharePoint/Dataverse で選択肢列にする", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly GroupBox _editor = new() { Text = "選んだ項目の変換", Dock = DockStyle.Fill, Padding = new Padding(6) };

    // 出力形式
    private readonly TableLayoutPanel _outForm = new() { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top };
    private readonly Dictionary<Control, OutputFormat[]> _outVisibility = [];
    private readonly ComboBox _format = Ui.Combo(Enum.GetValues<OutputFormat>().Select(TransformCatalog.FormatLabel), 330);

    // コード変換表
    private readonly ListBox _maps = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _mapName = Ui.Text(160);
    private readonly ComboBox _mapUnmatched = Ui.Combo(["そのまま出す", "空にする", "エラーにする", "既定値にする"], 130);
    private readonly TextBox _mapDefault = Ui.Text(120);
    private readonly DataGridView _mapGrid = Ui.Grid(readOnly: false);

    // 抽出条件・並び順
    private readonly DataGridView _filters = Ui.Grid(readOnly: false);
    private readonly TextBox _orderBy = Ui.Memo(readOnly: false);
    private readonly TextBox _distinctBy = Ui.Memo(readOnly: false);

    // プレビュー
    private readonly DataGridView _preview = Ui.Grid();
    private readonly Label _previewInfo = Ui.Label("「プレビュー更新」で先頭200件を変換します");
    private readonly TabControl _bottomTabs = new() { Dock = DockStyle.Fill };

    private static readonly string[] KindLabels = ["列", "固定値", "ひな形", "連番", "出力日時"];
    private static readonly string[] TypeLabels = Enum.GetValues<FieldType>().Select(TransformCatalog.TypeLabel).ToArray();

    public MappingPage(AppServices app)
    {
        _app = app;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        var bar1 = Ui.Flow(
            Ui.Label("変換定義"), _defs, Ui.Button("開く", async (_, _) => await OpenSelectedAsync()),
            Ui.Button("新規", (_, _) => { if (ConfirmDiscard()) LoadDefinition(NewDefinition(), null); }),
            Ui.Primary("保存（新しい版）", async (_, _) => await SaveAsync(false)),
            Ui.Button("別名で保存…", async (_, _) => await SaveAsync(true)),
            Ui.Button("一覧から削除", async (_, _) => await DeleteAsync()),
            Ui.Button("JSON 読込…", (_, _) => ImportJson()),
            Ui.Button("JSON 書出…", (_, _) => ExportJson()),
            Ui.Label("　版"), _versions, Ui.Button("この版を開く", async (_, _) => await OpenVersionAsync()), _state);
        var bar2 = Ui.Flow(Ui.Label("定義名"), _name, Ui.Label("元データ"), _source, Ui.Button("列を読込", async (_, _) => await LoadSourceColumnsAsync()),
            Ui.Label("説明"), _desc);
        Bind(_name, () => _def.Name, v => _def.Name = v);
        Bind(_desc, () => _def.Description, v => _def.Description = v);
        _source.SelectedIndexChanged += async (_, _) =>
        {
            if (_loading || _source.SelectedItem is not TableInfo t) return;
            _def.SourceTable = t.FullName;
            MarkDirty();
            await LoadSourceColumnsAsync();
        };

        BuildFieldGrid();
        BuildEditor();
        var fieldButtons = Ui.Flow(
            Ui.Button("項目を追加", (_, _) => AddField(new OutputField { Name = $"項目{_def.Fields.Count + 1}" })),
            Ui.Button("元の全列を追加", (_, _) => AddAllColumns()),
            Ui.Button("複製", (_, _) => { if (SelectedField is { } f) AddField(f.Clone()); }),
            Ui.Button("削除", (_, _) => RemoveField()),
            Ui.Button("↑", (_, _) => MoveField(-1), 36),
            Ui.Button("↓", (_, _) => MoveField(1), 36),
            Ui.Button("内部名を自動で付ける", (_, _) => { foreach (var f in _def.Fields) f.ApiName = ""; MappingFactory.AssignApiNames(_def.Fields); RefreshFieldGrid(); MarkDirty(); }));
        var fieldsPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        fieldsPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        fieldsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fieldsPanel.Controls.Add(_fields, 0, 0);
        fieldsPanel.Controls.Add(fieldButtons, 0, 1);

        var topSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        topSplit.Panel1.Controls.Add(Ui.Group("出力する項目（セルを直接編集できます）", fieldsPanel));
        topSplit.Panel2.Controls.Add(_editor);
        Ui.SplitRatio(topSplit, 0.64);

        _bottomTabs.TabPages.Add(new TabPage("出力形式") { Controls = { BuildOutputTab() }, AutoScroll = true });
        _bottomTabs.TabPages.Add(new TabPage("コード変換表") { Controls = { BuildCodeMapTab() } });
        _bottomTabs.TabPages.Add(new TabPage("抽出条件・並び順・重複除外") { Controls = { BuildFilterTab() } });
        _bottomTabs.TabPages.Add(new TabPage("プレビュー") { Controls = { BuildPreviewTab() } });

        var main = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        main.Panel1.Controls.Add(topSplit);
        main.Panel2.Controls.Add(_bottomTabs);
        Ui.SplitRatio(main, 0.52);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(bar1, 0, 0);
        root.Controls.Add(bar2, 0, 1);
        root.Controls.Add(main, 0, 2);
        Controls.Add(root);

        _app.TablesChanged += async () => await ReloadListsAsync();
        _app.MappingsChanged += async () => await ReloadListsAsync();
        _defs.SelectedIndexChanged += async (_, _) => await LoadVersionListAsync();
        LoadDefinition(_def, null);
    }

    private static MappingDefinition NewDefinition() => new() { Name = "新しい変換定義" };

    // ============================================================ 共通

    private void Bind(TextBox t, Func<string> get, Action<string> set)
    {
        _loaders.Add(() => t.Text = get());
        t.TextChanged += (_, _) => { if (!_loading) { set(t.Text); MarkDirty(); } };
    }

    private void Bind(CheckBox c, Func<bool> get, Action<bool> set)
    {
        _loaders.Add(() => c.Checked = get());
        c.CheckedChanged += (_, _) => { if (!_loading) { set(c.Checked); MarkDirty(); } };
    }

    private void Bind(NumericUpDown n, Func<decimal> get, Action<decimal> set)
    {
        _loaders.Add(() => n.Value = Math.Clamp(get(), n.Minimum, n.Maximum));
        n.ValueChanged += (_, _) => { if (!_loading) { set(n.Value); MarkDirty(); } };
    }

    private void Bind(ComboBox c, Func<int> get, Action<int> set)
    {
        _loaders.Add(() => c.SelectedIndex = Math.Clamp(get(), -1, c.Items.Count - 1));
        c.SelectedIndexChanged += (_, _) => { if (!_loading && c.SelectedIndex >= 0) { set(c.SelectedIndex); MarkDirty(); } };
    }

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        UpdateState();
    }

    private void UpdateState()
    {
        _state.Text = (_version.HasValue ? $"　編集中: {_def.Name} 第{_version}版" : "　編集中: 未保存の定義") + (_dirty ? "（変更あり）" : "");
        _state.ForeColor = _dirty ? Color.DarkOrange : Color.DimGray;
    }

    private bool ConfirmDiscard() => !_dirty || Ui.Confirm(this, "保存していない変更があります。破棄してよろしいですか。");

    internal bool IsDirty => _dirty;

    /// <summary>定義を画面に読み込む。</summary>
    internal void LoadDefinition(MappingDefinition def, int? version)
    {
        _def = def;
        _version = version;
        _loading = true;
        try
        {
            foreach (var l in _loaders) l();
            _format.SelectedIndex = (int)def.Output.Format;
            var t = _source.Items.Cast<TableInfo>().FirstOrDefault(x => x.FullName.Equals(NormalizeTable(def.SourceTable), StringComparison.OrdinalIgnoreCase));
            _source.SelectedItem = t;
            RefreshFieldGrid();
            RefreshMaps();
            RefreshFilters();
            _orderBy.Text = string.Join("\r\n", def.OrderBy);
            _distinctBy.Text = string.Join("\r\n", def.DistinctBy);
            UpdateOutputVisibility();
        }
        finally
        {
            _loading = false;
        }
        _dirty = false;
        UpdateState();
        _preview.DataSource = null;
        _preview.Columns.Clear();
        _ = LoadSourceColumnsAsync();
    }

    private static string NormalizeTable(string t)
    {
        var (s, n) = ColumnNames.SplitTable(t);
        return $"{s}.{n}";
    }

    internal async Task ReloadListsAsync()
    {
        try
        {
            var tables = await _app.Import.ListTablesAsync();
            var defs = await _app.Mappings.ListAsync();
            _loading = true;
            try
            {
                _source.Items.Clear();
                foreach (var t in tables) _source.Items.Add(t);
                _source.SelectedItem = _source.Items.Cast<TableInfo>().FirstOrDefault(x => x.FullName.Equals(NormalizeTable(_def.SourceTable), StringComparison.OrdinalIgnoreCase));
                var sel = _defs.SelectedItem as string;
                _defs.Items.Clear();
                foreach (var d in defs) _defs.Items.Add(d.Name);
                if (sel != null && _defs.Items.Contains(sel)) _defs.SelectedItem = sel;
                else if (_defs.Items.Contains(_def.Name)) _defs.SelectedItem = _def.Name;
            }
            finally
            {
                _loading = false;
            }
            await LoadVersionListAsync();
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _state.Text = "一覧を取得できません: " + ex.Message;
        }
    }

    private async Task LoadVersionListAsync()
    {
        if (_loading) return;
        _versions.Items.Clear();
        if (_defs.SelectedItem is not string name) return;
        foreach (var v in await _app.Mappings.VersionsAsync(name))
            _versions.Items.Add(new VersionItem(v.Version, $"第{v.Version}版 {v.SavedAt:MM/dd HH:mm} {v.SavedBy}{(string.IsNullOrEmpty(v.Comment) ? "" : "：" + v.Comment)}"));
        if (_versions.Items.Count > 0) _versions.SelectedIndex = 0;
    }

    private sealed record VersionItem(int Version, string Label)
    {
        public override string ToString() => Label;
    }

    private async Task OpenSelectedAsync()
    {
        if (_defs.SelectedItem is not string name || !ConfirmDiscard()) return;
        var r = await _app.Mappings.LoadAsync(name);
        if (r != null) LoadDefinition(r.Value.Definition, r.Value.Version);
    }

    private async Task OpenVersionAsync()
    {
        if (_defs.SelectedItem is not string name || _versions.SelectedItem is not VersionItem v || !ConfirmDiscard()) return;
        var r = await _app.Mappings.LoadAsync(name, v.Version);
        if (r != null) LoadDefinition(r.Value.Definition, r.Value.Version);
    }

    internal async Task<bool> SaveAsync(bool saveAs, string? comment = null)
    {
        CommitGridEdits();
        if (saveAs)
        {
            var newName = Prompt("別名で保存", "新しい定義名", _def.Name + "_コピー");
            if (string.IsNullOrWhiteSpace(newName)) return false;
            _def.Name = newName.Trim();
        }
        if (string.IsNullOrWhiteSpace(_def.Name)) { Ui.Info(this, "定義名を入力してください。"); return false; }
        comment ??= Prompt("保存", "この版の変更内容（任意）", "");
        if (comment == null) return false;
        try
        {
            var (ver, _) = await _app.Mappings.SaveAsync(_def, comment);
            _version = ver;
            _dirty = false;
            _loading = true;
            _name.Text = _def.Name;
            _loading = false;
            UpdateState();
            _app.RaiseMappingsChanged();
            _app.RaiseHistoryChanged();
            if (!_defs.Items.Contains(_def.Name)) _defs.Items.Add(_def.Name);
            _defs.SelectedItem = _def.Name;
            return true;
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
            return false;
        }
    }

    private async Task DeleteAsync()
    {
        if (_defs.SelectedItem is not string name) return;
        if (!Ui.Confirm(this, $"変換定義「{name}」を一覧から外します。\r\n（過去の版と出力履歴は残ります）")) return;
        await _app.Mappings.DeleteAsync(name);
        _app.RaiseMappingsChanged();
    }

    private void ImportJson()
    {
        using var d = new OpenFileDialog { Filter = "変換定義（*.json）|*.json" };
        if (d.ShowDialog(this) != DialogResult.OK || !ConfirmDiscard()) return;
        try
        {
            LoadDefinition(MappingRepository.FromJson(File.ReadAllText(d.FileName)), null);
            _dirty = true;
            UpdateState();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
        {
            Ui.Error(this, ex);
        }
    }

    private void ExportJson()
    {
        CommitGridEdits();
        using var d = new SaveFileDialog { Filter = "変換定義（*.json）|*.json", FileName = _def.Name + ".json" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(d.FileName, MappingRepository.ToJson(_def), new System.Text.UTF8Encoding(false));
    }

    private string? Prompt(string title, string label, string initial)
    {
        using var f = new Form { Text = title, Width = 460, Height = 170, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var tb = Ui.Text(400, initial);
        var ok = Ui.Primary("OK");
        ok.DialogResult = DialogResult.OK;
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(10) };
        p.Controls.Add(Ui.Label(label));
        p.Controls.Add(tb);
        p.Controls.Add(Ui.Flow(ok, cancel));
        f.Controls.Add(p);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        return f.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
    }

    private async Task LoadSourceColumnsAsync()
    {
        if (string.IsNullOrWhiteSpace(_def.SourceTable)) { _sourceColumns = []; UpdateColumnPickers(); return; }
        try
        {
            var (s, t) = ColumnNames.SplitTable(_def.SourceTable);
            var dt = await _app.Db.QueryTableAsync("SELECT c.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @s AND t.name = @t ORDER BY c.column_id", new { s, t });
            _sourceColumns = dt.Rows.Cast<DataRow>().Select(r => (string)r[0]).Where(c => !ColumnNames.IsSystemColumn(c)).ToList();
            _profile = await _app.Analysis.LoadLatestAsync(_def.SourceTable);
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _sourceColumns = [];
        }
        UpdateColumnPickers();
    }

    private void UpdateColumnPickers()
    {
        _pickColumn.Items.Clear();
        _pickColumn.Items.AddRange(_sourceColumns.Cast<object>().ToArray());
        var colCombo = (DataGridViewComboBoxColumn)_filters.Columns[0];
        colCombo.Items.Clear();
        foreach (var c in _sourceColumns.Union(_def.Filters.Select(f => f.Column)).Where(c => !string.IsNullOrEmpty(c))) colCombo.Items.Add(c);
        _fields.Invalidate();
    }

    // ============================================================ 項目の一覧

    private void BuildFieldGrid()
    {
        _fields.Columns.Add(Ui.Col("No", 36, readOnly: true));
        _fields.Columns.Add(Ui.Col("出力項目名", 130));
        _fields.Columns.Add(Ui.Col("内部名（英数字）", 110));
        var kind = new DataGridViewComboBoxColumn { HeaderText = "元の種類", Width = 76, FlatStyle = FlatStyle.Flat };
        kind.Items.AddRange(KindLabels);
        _fields.Columns.Add(kind);
        _fields.Columns.Add(Ui.Col("元の列・値", 130));
        var type = new DataGridViewComboBoxColumn { HeaderText = "型", Width = 64, FlatStyle = FlatStyle.Flat };
        type.Items.AddRange(TypeLabels);
        _fields.Columns.Add(type);
        _fields.Columns.Add(Ui.Col("入力書式", 90));
        _fields.Columns.Add(Ui.Col("出力書式", 90));
        _fields.Columns.Add(Ui.Col("長さ", 50));
        _fields.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "必須", Width = 40 });
        _fields.Columns.Add(Ui.Col("変換", 260, readOnly: true));
        _fields.Columns[10].DefaultCellStyle.ForeColor = Color.DimGray;
        _fields.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _fields.EditMode = DataGridViewEditMode.EditOnEnter;
        _fields.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_fields.IsCurrentCellDirty && _fields.CurrentCell is DataGridViewComboBoxCell or DataGridViewCheckBoxCell) _fields.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _fields.CellValueChanged += (_, e) => FieldCellChanged(e.RowIndex, e.ColumnIndex);
        _fields.CurrentCellChanged += (_, _) => LoadEditor();
        _fields.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _def.Fields.Count) return;
            var f = _def.Fields[e.RowIndex];
            if (e.ColumnIndex == 4 && f.SourceKind == SourceKind.Column && _sourceColumns.Count > 0 && !_sourceColumns.Contains(f.Source, StringComparer.OrdinalIgnoreCase))
                e.CellStyle!.BackColor = Ui.ErrorBack;
        };
        _fields.DataError += (_, e) => e.ThrowException = false;
    }

    private void RefreshFieldGrid()
    {
        bool was = _loading;
        _loading = true;
        try
        {
            int cur = _fields.CurrentCell?.RowIndex ?? 0;
            _fields.Rows.Clear();
            for (int i = 0; i < _def.Fields.Count; i++)
            {
                var f = _def.Fields[i];
                _fields.Rows.Add(i + 1, f.Name, f.ApiName, KindLabels[(int)f.SourceKind], f.Source, TypeLabels[(int)f.Type], f.InputFormat, f.Format,
                    f.Length == 0 ? "" : f.Length.ToString(), f.Required, Summary(f));
            }
            if (_fields.Rows.Count > 0) _fields.CurrentCell = _fields.Rows[Math.Clamp(cur, 0, _fields.Rows.Count - 1)].Cells[1];
        }
        finally
        {
            _loading = was;
        }
        LoadEditor();
    }

    private static string Summary(OutputField f)
    {
        var parts = f.Transforms.Select(TransformCatalog.Describe).ToList();
        if (f.DefaultValue.Length > 0) parts.Add($"空なら「{f.DefaultValue}」");
        if (f.AsChoice) parts.Add("選択肢列");
        return string.Join(" → ", parts);
    }

    private void FieldCellChanged(int row, int col)
    {
        if (_loading || row < 0 || row >= _def.Fields.Count) return;
        var f = _def.Fields[row];
        var v = Convert.ToString(_fields.Rows[row].Cells[col].Value) ?? "";
        switch (col)
        {
            case 1: f.Name = v; break;
            case 2: f.ApiName = v.Trim(); break;
            case 3: f.SourceKind = (SourceKind)Math.Max(0, Array.IndexOf(KindLabels, v)); break;
            case 4: f.Source = v; break;
            case 5: f.Type = (FieldType)Math.Max(0, Array.IndexOf(TypeLabels, v)); break;
            case 6: f.InputFormat = v; break;
            case 7: f.Format = v; break;
            case 8: f.Length = int.TryParse(v, out var n) ? Math.Max(0, n) : 0; break;
            case 9: f.Required = _fields.Rows[row].Cells[col].Value is true; break;
        }
        MarkDirty();
        if (col is 3 or 5) LoadEditor();
    }

    private void CommitGridEdits()
    {
        if (_fields.IsCurrentCellInEditMode) _fields.EndEdit();
        if (_filters.IsCurrentCellInEditMode) _filters.EndEdit();
        if (_mapGrid.IsCurrentCellInEditMode) _mapGrid.EndEdit();
        ReadFilters();
        ReadMapGrid();
        _def.OrderBy = _orderBy.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        _def.DistinctBy = _distinctBy.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    private OutputField? SelectedField
    {
        get
        {
            int i = _fields.CurrentCell?.RowIndex ?? -1;
            return i >= 0 && i < _def.Fields.Count ? _def.Fields[i] : null;
        }
    }

    private void AddField(OutputField f)
    {
        int at = (_fields.CurrentCell?.RowIndex ?? _def.Fields.Count - 1) + 1;
        _def.Fields.Insert(Math.Clamp(at, 0, _def.Fields.Count), f);
        RefreshFieldGrid();
        _fields.CurrentCell = _fields.Rows[Math.Clamp(at, 0, _fields.Rows.Count - 1)].Cells[1];
        MarkDirty();
    }

    private void AddAllColumns()
    {
        if (_sourceColumns.Count == 0) { Ui.Info(this, "元データを選んで「列を読込」してください。"); return; }
        foreach (var c in _sourceColumns.Where(c => !_def.Fields.Any(f => f.SourceKind == SourceKind.Column && f.Source == c)))
        {
            var prof = _profile?.Columns.FirstOrDefault(p => p.Name == c);
            _def.Fields.Add(prof != null ? MappingFactory.FieldFromColumn(prof, _def) : new OutputField { Name = c, Source = c });
        }
        RefreshFieldGrid();
        MarkDirty();
    }

    private void RemoveField()
    {
        if (SelectedField is not { } f) return;
        _def.Fields.Remove(f);
        RefreshFieldGrid();
        MarkDirty();
    }

    private void MoveField(int delta)
    {
        int i = _fields.CurrentCell?.RowIndex ?? -1;
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _def.Fields.Count) return;
        (_def.Fields[i], _def.Fields[j]) = (_def.Fields[j], _def.Fields[i]);
        RefreshFieldGrid();
        _fields.CurrentCell = _fields.Rows[j].Cells[1];
        MarkDirty();
    }

    // ============================================================ 選んだ項目の変換

    private void BuildEditor()
    {
        _steps.Format += (_, e) => { if (e.ListItem is TransformStep s) e.Value = TransformCatalog.Describe(s); };
        _stepKind.SelectedIndexChanged += (_, _) => UpdateArgLabels();
        _steps.SelectedIndexChanged += (_, _) =>
        {
            if (_steps.SelectedItem is not TransformStep s) return;
            _stepKind.SelectedIndex = TransformCatalog.All.ToList().FindIndex(i => i.Kind == s.Kind);
            _arg1.Text = s.Arg1;
            _arg2.Text = s.Arg2;
        };
        _pickColumn.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || SelectedField is not { } f || _pickColumn.SelectedItem is not string c) return;
            f.SourceKind = SourceKind.Column;
            f.Source = c;
            if (string.IsNullOrWhiteSpace(f.Name) || f.Name.StartsWith("項目", StringComparison.Ordinal)) f.Name = c;
            RefreshFieldGrid();
            MarkDirty();
        };

        var stepButtons = Ui.Flow(
            Ui.Button("追加", (_, _) => AddStep()),
            Ui.Button("選んだ変換を更新", (_, _) => UpdateStep()),
            Ui.Button("削除", (_, _) => RemoveStep()),
            Ui.Button("↑", (_, _) => MoveStep(-1), 36),
            Ui.Button("↓", (_, _) => MoveStep(1), 36));
        var stepForm = Ui.Form(("変換の種類", _stepKind), ("", Ui.Flow(_arg1Label, _arg1)), ("", Ui.Flow(_arg2Label, _arg2)));

        _default.TextChanged += (_, _) => EditField(f => f.DefaultValue = _default.Text);
        _overflow.SelectedIndexChanged += (_, _) => EditField(f => f.Overflow = (OverflowAction)_overflow.SelectedIndex);
        _align.SelectedIndexChanged += (_, _) => EditField(f => f.Align = (Align)_align.SelectedIndex);
        _pad.TextChanged += (_, _) => EditField(f => f.PadChar = _pad.Text);
        _scale.ValueChanged += (_, _) => EditField(f => f.Scale = (int)_scale.Value);
        _asChoice.CheckedChanged += (_, _) => EditField(f => f.AsChoice = _asChoice.Checked);
        var more = Ui.Form(
            ("元の列を選ぶ", _pickColumn),
            ("空のときの既定値", _default),
            ("長さを超えたら", _overflow),
            ("固定長の寄せ・埋め", Ui.Flow(_align, _pad, Ui.Label("（空=スペース）"))),
            ("小数の桁", _scale),
            ("", _asChoice));

        // 項目の設定が多いので、枠が低いときは縦にスクロールできるようにする（一覧は高さ固定）
        var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, RowCount = 6 };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.Controls.Add(Ui.Label("変換の順番（上から順に適用。型の変換は最後）", true), 0, 0);
        t.Controls.Add(_steps, 0, 1);
        t.Controls.Add(stepForm, 0, 2);
        t.Controls.Add(_stepHelp, 0, 3);
        t.Controls.Add(stepButtons, 0, 4);
        t.Controls.Add(more, 0, 5);
        _stepHelp.Dock = DockStyle.None;
        _stepHelp.AutoSize = true;
        _stepHelp.MaximumSize = new Size(520, 0);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(t);
        _editor.Controls.Add(scroll);
        UpdateArgLabels();
    }

    private void EditField(Action<OutputField> a)
    {
        if (_loading || SelectedField is not { } f) return;
        a(f);
        _fields.Rows[_def.Fields.IndexOf(f)].Cells[10].Value = Summary(f);
        MarkDirty();
    }

    private void LoadEditor()
    {
        var f = SelectedField;
        _editor.Enabled = f != null;
        if (f == null) return;
        bool was = _loading;
        _loading = true;
        try
        {
            _editor.Text = $"選んだ項目の変換：{f.Name}";
            _steps.Items.Clear();
            foreach (var s in f.Transforms) _steps.Items.Add(s);
            _pickColumn.SelectedItem = f.SourceKind == SourceKind.Column && _pickColumn.Items.Contains(f.Source) ? f.Source : null;
            _default.Text = f.DefaultValue;
            _overflow.SelectedIndex = (int)f.Overflow;
            _align.SelectedIndex = (int)f.Align;
            _pad.Text = f.PadChar;
            _scale.Value = Math.Clamp(f.Scale, 0, 18);
            _asChoice.Checked = f.AsChoice;
        }
        finally
        {
            _loading = was;
        }
    }

    private void UpdateArgLabels()
    {
        var info = TransformCatalog.All[Math.Max(0, _stepKind.SelectedIndex)];
        _arg1Label.Text = info.Arg1Label ?? "（引数なし）";
        _arg2Label.Text = info.Arg2Label ?? "";
        _arg1.Enabled = info.Arg1Label != null;
        _arg2.Enabled = _arg2.Visible = info.Arg2Label != null;
        _stepHelp.Text = info.Help;
    }

    private TransformStep StepFromInputs() => new()
    {
        Kind = TransformCatalog.All[Math.Max(0, _stepKind.SelectedIndex)].Kind,
        Arg1 = _arg1.Enabled ? _arg1.Text : "",
        Arg2 = _arg2.Enabled ? _arg2.Text : "",
    };

    private void AddStep()
    {
        if (SelectedField is not { } f) return;
        f.Transforms.Add(StepFromInputs());
        AfterStepChange(f, f.Transforms.Count - 1);
    }

    private void UpdateStep()
    {
        if (SelectedField is not { } f || _steps.SelectedIndex < 0) return;
        f.Transforms[_steps.SelectedIndex] = StepFromInputs();
        AfterStepChange(f, _steps.SelectedIndex);
    }

    private void RemoveStep()
    {
        if (SelectedField is not { } f || _steps.SelectedIndex < 0) return;
        f.Transforms.RemoveAt(_steps.SelectedIndex);
        AfterStepChange(f, Math.Min(_steps.SelectedIndex, f.Transforms.Count - 1));
    }

    private void MoveStep(int d)
    {
        if (SelectedField is not { } f) return;
        int i = _steps.SelectedIndex, j = i + d;
        if (i < 0 || j < 0 || j >= f.Transforms.Count) return;
        (f.Transforms[i], f.Transforms[j]) = (f.Transforms[j], f.Transforms[i]);
        AfterStepChange(f, j);
    }

    private void AfterStepChange(OutputField f, int select)
    {
        LoadEditor();
        if (select >= 0 && select < _steps.Items.Count) _steps.SelectedIndex = select;
        _fields.Rows[_def.Fields.IndexOf(f)].Cells[10].Value = Summary(f);
        MarkDirty();
    }

    // ============================================================ 出力形式

    private Control BuildOutputTab()
    {
        var all = Enum.GetValues<OutputFormat>();
        OutputFormat[] text = [OutputFormat.Delimited, OutputFormat.FixedWidth, OutputFormat.Xml, OutputFormat.SqlInsert];
        OutputFormat[] files = all.Where(f => f != OutputFormat.SqlTable).ToArray();
        OutputFormat[] csv = [OutputFormat.Delimited];
        OutputFormat[] sql = [OutputFormat.SqlInsert, OutputFormat.SqlTable];
        OutputFormat[] sp = [OutputFormat.SharePointList];
        OutputFormat[] dv = [OutputFormat.Dataverse];
        OutputFormat[] pp = [OutputFormat.SharePointList, OutputFormat.Dataverse];

        _outForm.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _outForm.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control c, OutputFormat[]? when = null)
        {
            _outForm.RowCount++;
            _outForm.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var l = Ui.Label(label);
            _outForm.Controls.Add(l, 0, _outForm.RowCount - 1);
            _outForm.Controls.Add(c, 1, _outForm.RowCount - 1);
            if (when != null) { _outVisibility[l] = when; _outVisibility[c] = when; }
        }

        _format.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _format.SelectedIndex < 0) return;
            _def.Output.Format = (OutputFormat)_format.SelectedIndex;
            if (_def.Output.Format is OutputFormat.SharePointList or OutputFormat.Dataverse) MappingFactory.AssignApiNames(_def.Fields);
            UpdateOutputVisibility();
            RefreshFieldGrid();
            MarkDirty();
        };
        var genScripts = Ui.Button("スクリプトだけ先に作る（列定義の確認用）…", (_, _) => GenerateScriptsOnly());
        Row("出力形式", Ui.Flow(_format, genScripts));
        _outVisibility[genScripts] = pp;

        var enc = Ui.Combo(TextEncodings.OutputNames, 140);
        Bind(enc, () => TextEncodings.OutputNames.ToList().IndexOf(_def.Output.Encoding), i => _def.Output.Encoding = TextEncodings.OutputNames[i]);
        var nl = Ui.Combo(["CRLF（Windows）", "LF（Linux）", "CR", "なし（固定長で改行しない）"], 200);
        Bind(nl, () => (int)_def.Output.NewLine, i => _def.Output.NewLine = (NewLineKind)i);
        Row("文字コード・改行", Ui.Flow(enc, nl), text.Append(OutputFormat.JsonLines).ToArray());

        var header = new CheckBox { Text = "1行目に項目名を出す", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        Bind(header, () => _def.Output.Header, v => _def.Output.Header = v);
        var eof = new CheckBox { Text = "末尾に EOF(0x1A)", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        Bind(eof, () => _def.Output.AppendEof, v => _def.Output.AppendEof = v);
        Row("", Ui.Flow(header, eof), [OutputFormat.Delimited, OutputFormat.FixedWidth]);

        var delim = Ui.Text(50);
        Bind(delim, () => _def.Output.Delimiter == "\t" ? "\\t" : _def.Output.Delimiter, v => _def.Output.Delimiter = v == "\\t" ? "\t" : v);
        var quote = Ui.Text(40);
        Bind(quote, () => _def.Output.Quote, v => _def.Output.Quote = v);
        var qmode = Ui.Combo(["必要なときだけ", "すべて囲む", "文字列だけ囲む", "囲まない"], 140);
        Bind(qmode, () => (int)_def.Output.QuoteMode, i => _def.Output.QuoteMode = (QuoteMode)i);
        Row("区切り・囲み", Ui.Flow(Ui.Label("区切り（\\t=タブ）"), delim, Ui.Label("囲み"), quote, qmode), csv);

        var nullText = Ui.Text(80);
        Bind(nullText, () => _def.Output.NullText, v => _def.Output.NullText = v);
        Row("空の値の表記", Ui.Flow(nullText, Ui.Label("（例: 空のまま / NULL / \\N）")), [OutputFormat.Delimited, OutputFormat.FixedWidth]);

        var fileName = Ui.Text(260);
        Bind(fileName, () => _def.Output.FileNameTemplate, v => _def.Output.FileNameTemplate = v);
        var split = Ui.Number(0, 100_000_000, 0, 110);
        Bind(split, () => _def.Output.SplitRows, v => _def.Output.SplitRows = (long)v);
        Row("ファイル名", Ui.Flow(fileName, Ui.Label("{name} {yyyyMMdd} {HHmmss} {seq}　分割"), split, Ui.Label("件ごと（0=分割しない）")), files);

        var indent = new CheckBox { Text = "字下げする", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        Bind(indent, () => _def.Output.JsonIndented, v => _def.Output.JsonIndented = v);
        Row("JSON", indent, [OutputFormat.Json]);
        var root = Ui.Text(100);
        Bind(root, () => _def.Output.XmlRootName, v => _def.Output.XmlRootName = v);
        var rowName = Ui.Text(100);
        Bind(rowName, () => _def.Output.XmlRowName, v => _def.Output.XmlRowName = v);
        Row("XML の要素名", Ui.Flow(Ui.Label("ルート"), root, Ui.Label("行"), rowName), [OutputFormat.Xml]);

        var target = Ui.Text(220);
        Bind(target, () => _def.Output.TargetTable, v => _def.Output.TargetTable = v);
        var apiName = Ui.Text(140);
        Bind(apiName, () => _def.Output.TargetApiName, v => _def.Output.TargetApiName = v);
        Row("移行先の名前", Ui.Flow(target, Ui.Label("英数字の名前"), apiName, Ui.Label("（SQL: schema.table ／ SharePoint: リスト名 ／ Dataverse: テーブル表示名）")), sql.Concat(pp).ToArray());

        var create = new CheckBox { Text = "CREATE TABLE を含める", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        Bind(create, () => _def.Output.SqlIncludeCreate, v => _def.Output.SqlIncludeCreate = v);
        var per = Ui.Number(1, 1000, 500, 80);
        Bind(per, () => _def.Output.SqlRowsPerInsert, v => _def.Output.SqlRowsPerInsert = (int)v);
        Row("INSERT 文", Ui.Flow(create, Ui.Label("1文あたり"), per, Ui.Label("行")), [OutputFormat.SqlInsert]);
        var tcs = Ui.Text(420);
        Bind(tcs, () => _def.Output.TargetConnectionString, v => _def.Output.TargetConnectionString = v);
        var truncate = new CheckBox { Text = "出力前に空にする", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        Bind(truncate, () => _def.Output.TruncateTarget, v => _def.Output.TruncateTarget = v);
        Row("接続先（空=この管理DB）", Ui.Flow(tcs, truncate), [OutputFormat.SqlTable]);

        var site = Ui.Text(360);
        Bind(site, () => _def.Output.SharePointSiteUrl, v => _def.Output.SharePointSiteUrl = v);
        var client = Ui.Text(280);
        Bind(client, () => _def.Output.SharePointClientId, v => _def.Output.SharePointClientId = v);
        var titleField = Ui.Text(140);
        Bind(titleField, () => _def.Output.SharePointTitleField, v => _def.Output.SharePointTitleField = v);
        Row("SharePoint サイト URL", site, sp);
        Row("PnP 用アプリのクライアントID", client, sp);
        Row("Title 列に入れる項目", Ui.Flow(titleField, Ui.Label("（空=最初の文字列項目）")), sp);

        var dvUrl = Ui.Text(360);
        Bind(dvUrl, () => _def.Output.DataverseUrl, v => _def.Output.DataverseUrl = v);
        var prefix = Ui.Text(70);
        Bind(prefix, () => _def.Output.DataversePrefix, v => _def.Output.DataversePrefix = v);
        var sol = Ui.Text(160);
        Bind(sol, () => _def.Output.DataverseSolution, v => _def.Output.DataverseSolution = v);
        var prim = Ui.Text(140);
        Bind(prim, () => _def.Output.DataversePrimaryField, v => _def.Output.DataversePrimaryField = v);
        var dvBatch = Ui.Number(1, 1000, 500, 80);
        Bind(dvBatch, () => _def.Output.DataverseBatchSize, v => _def.Output.DataverseBatchSize = (int)v);
        var lang = Ui.Number(1025, 1106, 1041, 70);
        Bind(lang, () => _def.Output.DataverseLanguageCode, v => _def.Output.DataverseLanguageCode = (int)v);
        Row("Dataverse 環境 URL", dvUrl, dv);
        Row("発行者プレフィックス・ソリューション", Ui.Flow(prefix, Ui.Label("_ 　ソリューション一意名"), sol, Ui.Label("（空=既定）")), dv);
        Row("主列に入れる項目・一括件数・言語", Ui.Flow(prim, Ui.Label("$batch"), dvBatch, Ui.Label("件（上限1000）　ラベル言語"), lang), dv);

        var errRows = Ui.Combo(["エラー行は出さずエラーファイルへ", "エラー項目を空にして出す", "最初のエラーで中止"], 260);
        Bind(errRows, () => (int)_def.Output.ErrorRows, i => _def.Output.ErrorRows = (ErrorRowAction)i);
        Row("変換エラーの行", errRows);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(_outForm);
        return scroll;
    }

    private void UpdateOutputVisibility()
    {
        var f = _def.Output.Format;
        foreach (var (c, when) in _outVisibility) c.Visible = when.Contains(f);
    }

    private void GenerateScriptsOnly()
    {
        CommitGridEdits();
        using var d = new FolderBrowserDialog { Description = "スクリプト・列一覧・手順書を作るフォルダー（データ CSV は ④ 出力で作成）" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var files = ExportService.GenerateScriptsOnly(_def, d.SelectedPath);
            Ui.Info(this, "作成しました:\r\n" + string.Join("\r\n", files.Select(f => Path.GetFileName(f.Path))) + "\r\n\r\n選択肢列の候補はコード変換表の変換後の値から作っています。実データの値で作るには ④ 出力を実行してください。");
            Ui.OpenPath(d.SelectedPath);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    // ============================================================ コード変換表

    private Control BuildCodeMapTab()
    {
        _maps.Format += (_, e) => { if (e.ListItem is CodeMapTable m) e.Value = $"{m.Name}（{m.Entries.Count}件）"; };
        _maps.SelectedIndexChanged += (_, _) => LoadMapGrid();
        _mapGrid.Columns.Add(Ui.Col("変換前（旧コード）", 180));
        _mapGrid.Columns.Add(Ui.Col("変換後（新コード・名称）", 220));
        _mapGrid.AllowUserToAddRows = true;
        _mapGrid.AllowUserToDeleteRows = true;
        _mapGrid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _mapGrid.CellEndEdit += (_, _) => { ReadMapGrid(); MarkDirty(); };
        _mapGrid.UserDeletedRow += (_, _) => { ReadMapGrid(); MarkDirty(); };
        _mapName.TextChanged += (_, _) => { if (!_loading && _maps.SelectedItem is CodeMapTable m) { m.Name = _mapName.Text; MarkDirty(); _maps.Refresh(); } };
        _mapUnmatched.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _maps.SelectedItem is not CodeMapTable m) return;
            m.Unmatched = new[] { "Keep", "Empty", "Error", "Default" }[_mapUnmatched.SelectedIndex];
            MarkDirty();
        };
        _mapDefault.TextChanged += (_, _) => { if (!_loading && _maps.SelectedItem is CodeMapTable m) { m.UnmatchedValue = _mapDefault.Text; MarkDirty(); } };

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(_maps, 0, 0);
        left.Controls.Add(Ui.Flow(
            Ui.Button("表を追加", (_, _) => { _def.CodeMaps.Add(new CodeMapTable { Name = $"変換表{_def.CodeMaps.Count + 1}" }); RefreshMaps(_def.CodeMaps.Count - 1); MarkDirty(); }),
            Ui.Button("解析結果の値から作る…", (_, _) => MapFromProfile()),
            Ui.Button("CSV から読込…", (_, _) => MapFromCsv()),
            Ui.Button("削除", (_, _) => { if (_maps.SelectedItem is CodeMapTable m) { _def.CodeMaps.Remove(m); RefreshMaps(); MarkDirty(); } })), 0, 1);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.Controls.Add(Ui.Flow(Ui.Label("表の名前"), _mapName, Ui.Label("表に無い値は"), _mapUnmatched, Ui.Label("既定値"), _mapDefault), 0, 0);
        right.Controls.Add(Ui.Label("項目の変換に「コード変換表」を追加し、引数に表の名前を入れると使えます。"), 0, 1);
        right.Controls.Add(_mapGrid, 0, 2);

        var s = new SplitContainer { Dock = DockStyle.Fill };
        s.Panel1.Controls.Add(left);
        s.Panel2.Controls.Add(right);
        Ui.SplitRatio(s, 0.35);
        return s;
    }

    private void RefreshMaps(int select = 0)
    {
        _maps.Items.Clear();
        foreach (var m in _def.CodeMaps) _maps.Items.Add(m);
        if (_maps.Items.Count > 0) _maps.SelectedIndex = Math.Clamp(select, 0, _maps.Items.Count - 1);
        else LoadMapGrid();
    }

    private void LoadMapGrid()
    {
        bool was = _loading;
        _loading = true;
        try
        {
            _mapGrid.Rows.Clear();
            if (_maps.SelectedItem is not CodeMapTable m) { _mapName.Text = ""; return; }
            _mapName.Text = m.Name;
            _mapUnmatched.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "Keep", "Empty", "Error", "Default" }, m.Unmatched));
            _mapDefault.Text = m.UnmatchedValue;
            foreach (var e in m.Entries) _mapGrid.Rows.Add(e.From, e.To);
        }
        finally
        {
            _loading = was;
        }
    }

    private void ReadMapGrid()
    {
        if (_maps.SelectedItem is not CodeMapTable m) return;
        m.Entries = _mapGrid.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow)
            .Select(r => new CodeMapEntry { From = Convert.ToString(r.Cells[0].Value) ?? "", To = Convert.ToString(r.Cells[1].Value) ?? "" })
            .Where(e => e.From.Length > 0 || e.To.Length > 0).ToList();
        _maps.Refresh();
    }

    private void MapFromProfile()
    {
        var candidates = _profile?.Columns.Where(c => c.TopValues.Count > 0 && !c.DistinctCapped && c.DistinctCount <= ColumnProfiler.CodeCardinalityLimit).ToList() ?? [];
        if (candidates.Count == 0) { Ui.Info(this, "元データの解析結果に、値の種類が少ない列がありません（②で解析してください）。"); return; }
        using var f = new Form { Text = "変換表を作る列", Width = 360, Height = 380, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog };
        var lb = new ListBox { Dock = DockStyle.Fill };
        foreach (var c in candidates) lb.Items.Add($"{c.Name}（{c.DistinctCount}種類）");
        var ok = Ui.Primary("作成");
        ok.DialogResult = DialogResult.OK;
        ok.Dock = DockStyle.Bottom;
        f.Controls.Add(lb);
        f.Controls.Add(ok);
        if (f.ShowDialog(this) != DialogResult.OK || lb.SelectedIndex < 0) return;
        var map = MappingFactory.CodeMapFromColumn(candidates[lb.SelectedIndex]);
        _def.CodeMaps.Add(map);
        RefreshMaps(_def.CodeMaps.Count - 1);
        MarkDirty();
    }

    private void MapFromCsv()
    {
        using var d = new OpenFileDialog { Filter = "CSV（*.csv;*.txt）|*.csv;*.txt" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var (_, rows, _, _) = RecordSource.Preview(d.FileName, new SourceOptions { HasHeader = true, EmptyAsNull = false }, 100_000);
            var map = new CodeMapTable { Name = Path.GetFileNameWithoutExtension(d.FileName), Unmatched = "Error" };
            map.Entries = rows.Where(r => r.Length >= 2).Select(r => new CodeMapEntry { From = r[0] ?? "", To = r[1] ?? "" }).ToList();
            _def.CodeMaps.Add(map);
            RefreshMaps(_def.CodeMaps.Count - 1);
            MarkDirty();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Ui.Error(this, ex);
        }
    }

    // ============================================================ 抽出条件・並び順

    private Control BuildFilterTab()
    {
        var col = new DataGridViewComboBoxColumn { HeaderText = "元の列", Width = 180, FlatStyle = FlatStyle.Flat };
        var op = new DataGridViewComboBoxColumn { HeaderText = "条件", Width = 150, FlatStyle = FlatStyle.Flat };
        op.Items.AddRange(Enum.GetValues<FilterOperator>().Select(TransformCatalog.OperatorLabel).Cast<object>().ToArray());
        _filters.Columns.Add(col);
        _filters.Columns.Add(op);
        _filters.Columns.Add(Ui.Col("値", 200));
        _filters.AllowUserToAddRows = true;
        _filters.AllowUserToDeleteRows = true;
        _filters.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _filters.EditMode = DataGridViewEditMode.EditOnEnter;
        _filters.DataError += (_, e) => e.ThrowException = false;
        _filters.CellEndEdit += (_, _) => { ReadFilters(); MarkDirty(); };
        _filters.UserDeletedRow += (_, _) => { ReadFilters(); MarkDirty(); };
        _orderBy.TextChanged += (_, _) => MarkDirty();
        _distinctBy.TextChanged += (_, _) => MarkDirty();
        _orderBy.WordWrap = _distinctBy.WordWrap = true;

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 23));
        t.Controls.Add(Ui.Group("抽出条件（元の値で判定・すべて満たす行を出力）", _filters), 0, 0);
        t.Controls.Add(Ui.Group("並び順（元の列名を1行に1つ。先頭に - で降順）", _orderBy), 1, 0);
        t.Controls.Add(Ui.Group("重複除外（出力項目名を1行に1つ。同じ値の2件目以降を除く）", _distinctBy), 2, 0);
        return t;
    }

    private void RefreshFilters()
    {
        _filters.Rows.Clear();
        var colCombo = (DataGridViewComboBoxColumn)_filters.Columns[0];
        foreach (var f in _def.Filters)
        {
            if (!colCombo.Items.Contains(f.Column)) colCombo.Items.Add(f.Column);
            _filters.Rows.Add(f.Column, TransformCatalog.OperatorLabel(f.Operator), f.Value);
        }
    }

    private void ReadFilters()
    {
        var ops = Enum.GetValues<FilterOperator>();
        _def.Filters = _filters.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow && r.Cells[0].Value is string s && s.Length > 0)
            .Select(r => new FilterCondition
            {
                Column = (string)r.Cells[0].Value!,
                Operator = ops.FirstOrDefault(o => TransformCatalog.OperatorLabel(o) == Convert.ToString(r.Cells[1].Value)),
                Value = Convert.ToString(r.Cells[2].Value) ?? "",
            }).ToList();
    }

    // ============================================================ プレビュー

    private Control BuildPreviewTab()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2 };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        t.Controls.Add(Ui.Flow(Ui.Primary("プレビュー更新", async (_, _) => await PreviewAsync()), Ui.Button("④ この定義で出力する", async (_, _) => await GoExportAsync()), _previewInfo), 0, 0);
        t.Controls.Add(_preview, 0, 1);
        _preview.ShowCellToolTips = true;
        return t;
    }

    internal async Task PreviewAsync()
    {
        CommitGridEdits();
        _bottomTabs.SelectedIndex = 3;
        try
        {
            var pr = await _app.Export.PreviewAsync(_def, 200);
            _preview.DataSource = null;
            _preview.Columns.Clear();
            _preview.Columns.Add(Ui.Col("元の行", 60));
            foreach (var f in _def.Fields) _preview.Columns.Add(Ui.Col(f.Name, 110));
            _preview.Columns.Add(Ui.Col("エラー", 300));
            int errors = 0;
            foreach (var (srcRow, row, _) in pr.Rows)
            {
                var vals = new object?[_def.Fields.Count + 2];
                vals[0] = srcRow;
                for (int i = 0; i < row.Text.Length; i++) vals[i + 1] = row.Text[i];
                vals[^1] = string.Join(" ／ ", row.Errors.Select(e => $"{e.Field}: {e.Reason}（{e.Value}）"));
                int r = _preview.Rows.Add(vals);
                if (row.HasError)
                {
                    errors++;
                    _preview.Rows[r].Cells[^1].Style.BackColor = Ui.ErrorBack;
                    foreach (var e in row.Errors)
                    {
                        int ci = _def.Fields.FindIndex(f => f.Name == e.Field);
                        if (ci < 0) continue;
                        var cell = _preview.Rows[r].Cells[ci + 1];
                        cell.Style.BackColor = Ui.ErrorBack;
                        cell.ToolTipText = $"{e.Reason}：元の値「{e.Value}」";
                    }
                }
            }
            _previewInfo.Text = $"元データ {pr.TotalSourceRows:N0} 行のうち先頭 {pr.ScannedRows:N0} 行を見て {pr.Rows.Count:N0} 件を表示（抽出条件で除外 {pr.Filtered:N0}・エラー {errors} 件）";
            _previewInfo.ForeColor = errors > 0 ? Color.Firebrick : SystemColors.ControlText;
        }
        catch (MappingException ex)
        {
            _previewInfo.Text = "定義に誤りがあります";
            _previewInfo.ForeColor = Color.Firebrick;
            Ui.Info(this, ex.Message, "変換定義の確認");
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    private async Task GoExportAsync()
    {
        CommitGridEdits();
        if (_dirty || !_version.HasValue)
        {
            if (!Ui.Confirm(this, "出力は保存した版で行います（履歴に版が残るため）。いま保存しますか。")) return;
            if (!await SaveAsync(false, "出力前に保存")) return;
        }
        _app.GoTo(AppServices.TabExport, _def.Name);
    }

    // ============================================================ 外からの依頼

    /// <summary>解析結果から新しい定義を作って開く。</summary>
    internal void CreateFromProfile(TableProfile p)
    {
        if (!ConfirmDiscard()) return;
        var def = MappingFactory.FromProfile(p);
        foreach (var c in p.Columns.Where(c => c.LooksLikeCode && c.Kind == InferredKind.Text))
        {
            // 旧コード→旧コードのひな形を作り、項目の変換に組み込んでおく（変換後の値は利用者が書き換える）
            def.CodeMaps.Add(MappingFactory.CodeMapFromColumn(c));
            var f = def.Fields.FirstOrDefault(x => x.Source == c.Name);
            f?.Transforms.Add(new TransformStep { Kind = TransformKind.CodeMap, Arg1 = c.Name });
        }
        LoadDefinition(def, null);
        _profile = p;
        _dirty = true;
        UpdateState();
    }

    internal void OpenDefinition(MappingDefinition def, string note)
    {
        if (!ConfirmDiscard()) return;
        LoadDefinition(def, null);
        _dirty = true;
        _state.Text = "　" + note + "（保存すると新しい版になります）";
        _state.ForeColor = Color.DarkOrange;
    }

    internal async Task OpenByNameAsync(string name)
    {
        await ReloadListsAsync();
        var r = await _app.Mappings.LoadAsync(name);
        if (r != null) LoadDefinition(r.Value.Definition, r.Value.Version);
        _defs.SelectedItem = name;
    }

    internal void SelectBottomTab(int i) => _bottomTabs.SelectedIndex = i;
    internal void SelectField(int i) { if (i < _fields.Rows.Count) _fields.CurrentCell = _fields.Rows[i].Cells[1]; }
}
