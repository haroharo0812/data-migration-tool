using System.Data;
using System.Diagnostics;

namespace DataMigration.App.Ui;

/// <summary>画面部品を作る小さな補助（見た目をそろえるため）。</summary>
internal static class Ui
{
    public static readonly Color Accent = Color.FromArgb(15, 108, 189);
    public static readonly Color ErrorBack = Color.FromArgb(255, 228, 228);
    public static readonly Color WarnBack = Color.FromArgb(255, 246, 214);
    public static readonly Color OkBack = Color.FromArgb(226, 245, 230);
    public static readonly Color HeaderBack = Color.FromArgb(238, 243, 248);

    public static Button Button(string text, EventHandler? onClick = null, int width = 0)
    {
        var b = new Button { Text = text, AutoSize = width == 0, Height = 28, Margin = new Padding(3), UseVisualStyleBackColor = true };
        if (width > 0) b.Width = width;
        if (onClick != null) b.Click += onClick;
        return b;
    }

    public static Button Primary(string text, EventHandler? onClick = null)
    {
        var b = Button(text, onClick);
        b.BackColor = Accent;
        b.ForeColor = Color.White;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.Font = new Font(b.Font, FontStyle.Bold);
        b.Padding = new Padding(8, 0, 8, 0);
        return b;
    }

    public static Label Label(string text, bool bold = false) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(3, 7, 3, 3),
        Font = bold ? new Font(SystemFonts.MessageBoxFont ?? Control.DefaultFont, FontStyle.Bold) : Control.DefaultFont,
    };

    public static Label Title(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Yu Gothic UI", 12f, FontStyle.Bold),
        ForeColor = Accent,
        Margin = new Padding(3, 3, 3, 6),
    };

    public static FlowLayoutPanel Flow(params Control[] controls)
    {
        var f = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
        f.Controls.AddRange(controls);
        return f;
    }

    public static ComboBox Combo(IEnumerable<string> items, int width = 160, bool editable = false)
    {
        var c = new ComboBox { Width = width, DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList, Margin = new Padding(3, 4, 3, 3) };
        c.Items.AddRange(items.Cast<object>().ToArray());
        if (c.Items.Count > 0 && !editable) c.SelectedIndex = 0;
        return c;
    }

    public static TextBox Text(int width = 200, string text = "") => new() { Width = width, Text = text, Margin = new Padding(3, 4, 3, 3) };

    public static NumericUpDown Number(decimal min, decimal max, decimal value, int width = 90) =>
        new() { Minimum = min, Maximum = max, Value = value, Width = width, ThousandsSeparator = true, Margin = new Padding(3, 4, 3, 3) };

    public static DataGridView Grid(bool readOnly = true)
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = readOnly,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.FixedSingle,
            EnableHeadersVisualStyles = false,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        };
        g.ColumnHeadersDefaultCellStyle.BackColor = HeaderBack;
        g.ColumnHeadersDefaultCellStyle.Font = new Font(Control.DefaultFont, FontStyle.Bold);
        g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(204, 228, 247);
        g.DefaultCellStyle.SelectionForeColor = Color.Black;
        g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 251, 253);
        typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(g, true);
        return g;
    }

    public static DataGridViewTextBoxColumn Col(string header, int width, bool readOnly = false, string? name = null) =>
        new() { HeaderText = header, Width = width, ReadOnly = readOnly, Name = name ?? header, SortMode = DataGridViewColumnSortMode.NotSortable };

    public static TextBox Memo(bool readOnly = true) => new()
    {
        Multiline = true,
        ReadOnly = readOnly,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Dock = DockStyle.Fill,
        Font = new Font("BIZ UDゴシック", 9.5f),
        BackColor = SystemColors.Window,
    };

    public static GroupBox Group(string text, Control content)
    {
        var g = new GroupBox { Text = text, Dock = DockStyle.Fill, Padding = new Padding(8) };
        content.Dock = DockStyle.Fill;
        g.Controls.Add(content);
        return g;
    }

    /// <summary>中身の高さに合わせて伸び縮みする枠（上に詰めて置く）。</summary>
    public static GroupBox AutoGroup(string text, Control content)
    {
        var g = new GroupBox { Text = text, Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8) };
        content.Dock = DockStyle.Top;
        g.Controls.Add(content);
        return g;
    }

    /// <summary>ラベルと入力欄を2列で並べる表。</summary>
    public static TableLayoutPanel Form(params (string Label, Control Control)[] rows)
    {
        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var (label, control) in rows) AddRow(t, label, control);
        return t;
    }

    public static void AddRow(TableLayoutPanel t, string label, Control control)
    {
        t.RowCount++;
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.Controls.Add(Label(label), 0, t.RowCount - 1);
        t.Controls.Add(control, 1, t.RowCount - 1);
    }

    /// <summary>DataGridView に DataTable を流し込み、列幅を中身に合わせる（上限あり）。</summary>
    public static void Bind(DataGridView g, DataTable dt, int maxWidth = 320)
    {
        g.DataSource = null;
        g.Columns.Clear();
        g.DataSource = dt;
        foreach (DataGridViewColumn c in g.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
        g.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells);
        foreach (DataGridViewColumn c in g.Columns) if (c.Width > maxWidth) c.Width = maxWidth;
    }

    public static void Error(IWin32Window? owner, Exception ex, string? title = null) =>
        MessageBox.Show(owner, ex.Message, title ?? "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);

    public static void Info(IWin32Window? owner, string text, string title = "データ移行ツール") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

    public static bool Confirm(IWin32Window? owner, string text, string title = "確認") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;

    public static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    public static void SelectInExplorer(string path)
    {
        try
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };

    /// <summary>SplitContainer の分割位置は実寸が決まってから割合で決める（生成直後に入れると効かない）。</summary>
    public static void SplitRatio(SplitContainer s, double ratio)
    {
        void Apply(object? sender, EventArgs e)
        {
            int total = s.Orientation == Orientation.Vertical ? s.Width : s.Height;
            if (total <= s.Panel1MinSize + s.Panel2MinSize + s.SplitterWidth) return;
            try
            {
                s.SplitterDistance = Math.Clamp((int)(total * ratio), s.Panel1MinSize, total - s.Panel2MinSize - s.SplitterWidth);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            s.SizeChanged -= Apply;
            s.HandleCreated -= Apply;
        }
        s.SizeChanged += Apply;
        s.HandleCreated += Apply;
    }
}
