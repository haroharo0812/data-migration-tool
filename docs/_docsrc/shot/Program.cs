using System.Drawing.Imaging;
using System.Reflection;
using DataMigration.Core.Data;
using DataMigration.Core.Text;

// 撮影専用 (DATAMIGRATION_CONNECTION で撮影用 DB を指す)。
internal static class Program
{
    static Assembly A;
    static Type T(string n) => A.GetType("DataMigration.App." + n, true);
    static object Get(object o, string p) => o.GetType().GetProperty(p, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(o);
    static object Call(object o, string m, params object[] a)
    {
        var mi = o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).First(x => x.Name == m && x.GetParameters().Length == a.Length);
        return mi.Invoke(o, a);
    }

    [STAThread]
    static int Main(string[] args)
    {
        var dir = args[0];
        TextEncodings.EnsureRegistered();
        ApplicationConfiguration.Initialize();
        A = Assembly.Load("DataMigrationTool");
        var settings = AppSettings.Load();
        var app = Activator.CreateInstance(T("AppServices"), settings);
        var form = (Form)Activator.CreateInstance(T("MainForm"), app);
        int code = 0;
        form.Shown += async (_, _) =>
        {
            try
            {
                var run = T("ScreenShots").GetMethod("RunAsync", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                await (Task)run.Invoke(null, [form, app, dir]);
                var tabs = (TabControl)Get(form, "Tabs");
                // ② 構造解析の下段タブ
                tabs.SelectedIndex = 1; await Settle();
                var ana = (Control)Get(form, "AnalysisPage");
                var at = Find<TabControl>(ana);
                for (int i = 1; i < at.TabPages.Count; i++) { at.SelectedIndex = i; await Settle(); Save(form, dir, $"03_構造解析_{i + 1}.png"); }
                at.SelectedIndex = 0;
                // ③ 変換定義の下段タブ (抽出条件・プレビュー)
                tabs.SelectedIndex = 2; await Settle();
                var map = Get(form, "MappingPage");
                Call(map, "SelectBottomTab", 2); await Settle(); Save(form, dir, "06b_変換定義_抽出条件.png");
                // ④ 出力 (撮影フローの結果)
                // ⑤ 履歴の行を選んで詳細
                tabs.SelectedIndex = 4; await Settle(800);
                var hist = (Control)Get(form, "HistoryPage");
                var grids = FindAll<DataGridView>(hist);
                var list = grids[0];
                for (int r = 0; r < list.Rows.Count; r++)
                    if (Convert.ToString(list.Rows[r].Cells[3].Value) == "警告あり") { list.CurrentCell = list.Rows[r].Cells[0]; break; }
                await Settle(1000); Save(form, dir, "08b_履歴_取込詳細.png");
                // メニュー
                var menu = form.MainMenuStrip;
                var file = (ToolStripMenuItem)menu.Items[0];
                file.ShowDropDown(); await Settle();
                SaveScreen(form, file.DropDown, dir, "09_メニュー_ファイル.png");
                file.HideDropDown();
                // ダイアログ
                var cd = (Form)Activator.CreateInstance(T("Ui.ConnectionDialog"), settings.ConnectionString);
                await Dialog(cd, dir, "10_接続設定.png");
                var td = (Form)Activator.CreateInstance(T("Ui.TablesDialog"), app);
                await Dialog(td, dir, "11_取込テーブルの管理.png");
            }
            catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString()); code = 1; }
            form.Close();
        };
        Application.Run(form);
        return code;
    }

    static async Task Dialog(Form f, string dir, string name)
    {
        f.StartPosition = FormStartPosition.Manual; f.Location = new Point(40, 40);
        f.Show(); await Settle(1200);
        Save(f, dir, name); f.Close(); f.Dispose(); await Settle();
    }

    static T Find<T>(Control root) where T : Control => FindAll<T>(root).FirstOrDefault();
    static List<T> FindAll<T>(Control root) where T : Control
    {
        var l = new List<T>();
        foreach (Control c in root.Controls) { if (c is T t) l.Add(t); l.AddRange(FindAll<T>(c)); }
        return l;
    }
    static async Task Settle(int ms = 500) { for (int i = 0; i < ms / 50; i++) { Application.DoEvents(); await Task.Delay(50); } }
    static void Save(Form form, string dir, string name)
    {
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(Path.Combine(dir, name), ImageFormat.Png);
    }
    static void SaveScreen(Form form, ToolStripDropDown dd, string dir, string name)
    {
        // メインウィンドウ上部とドロップダウンを画面から取り込む
        var r = Rectangle.Union(new Rectangle(form.Location, new Size(Math.Min(form.Width, 700), 260)), dd.Bounds);
        using var bmp = new Bitmap(r.Width, r.Height);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        bmp.Save(Path.Combine(dir, name), ImageFormat.Png);
    }
}

