using System.Drawing.Imaging;
using DataMigration.Core.Data;
using DataMigration.Core.Mapping;
using DataMigration.Core.Samples;
using DataMigration.Core.Text;

namespace DataMigration.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        TextEncodings.EnsureRegistered();
        ApplicationConfiguration.Initialize();
        var settings = AppSettings.Load();
        var app = new AppServices(settings);
        var form = new MainForm(app);

        int shots = Array.IndexOf(args, "--shots");
        if (shots >= 0)
        {
            var dir = args.Length > shots + 1 ? args[shots + 1] : Path.Combine(AppContext.BaseDirectory, "shots");
            int code = 0;
            form.Shown += async (_, _) =>
            {
                try
                {
                    await ScreenShots.RunAsync(form, app, dir);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString());
                    code = 1;
                }
                form.Close();
            };
            Application.Run(form);
            return code;
        }

        Application.Run(form);
        return 0;
    }
}

/// <summary>
/// 画面の自動撮影（--shots フォルダー）。サンプルファイルを作り、実際に ①→⑤ を操作しながら各画面を PNG にする。
/// 別プロセスからの UI 操作は他アプリにキーが飛ぶ危険があるので、アプリ自身が DrawToBitmap で撮る。
/// </summary>
internal static class ScreenShots
{
    public static async Task RunAsync(MainForm form, AppServices app, string dir)
    {
        Directory.CreateDirectory(dir);
        form.WindowState = FormWindowState.Normal;
        form.Size = new Size(1500, 940);
        await form.InitAsync();

        // ① 取込
        var samples = Path.Combine(dir, "samples");
        var gen = SampleDataGenerator.Generate(samples, 2000, 100_000);
        foreach (var g in gen) form.ImportPage.AddFiles([g.Path], g.Options);
        form.Tabs.SelectedIndex = AppServices.TabImport;
        await Settle();
        await form.ImportPage.RunForShotsAsync();
        form.ImportPage.SelectFile(0);
        await Settle();
        Save(form, dir, "01_取込.png");
        form.ImportPage.SelectFile(2);
        await Settle();
        Save(form, dir, "02_取込_固定長.png");

        // ② 構造解析
        form.Tabs.SelectedIndex = AppServices.TabAnalysis;
        await form.AnalysisPage.ReloadTablesAsync();
        form.AnalysisPage.SelectTable("stg.旧販売_顧客マスタ");
        await form.AnalysisPage.RunForShotsAsync();
        form.AnalysisPage.SelectColumn("顧客名");
        await Settle();
        Save(form, dir, "03_構造解析.png");

        // ③ 変換定義（サンプルの Dataverse 向け定義を開いてプレビュー）
        form.Tabs.SelectedIndex = AppServices.TabMapping;
        var def = SampleMappings.Customers("stg.旧販売_顧客マスタ", OutputFormat.Dataverse);
        def.Output.DataverseUrl = "https://contoso.crm7.dynamics.com/";
        form.MappingPage.LoadDefinition(def, null);
        await form.MappingPage.ReloadListsAsync();
        await Settle(800);
        form.MappingPage.SelectField(6);
        await form.MappingPage.PreviewAsync();
        await Settle();
        Save(form, dir, "04_変換定義_プレビュー.png");
        form.MappingPage.SelectBottomTab(0);
        await Settle();
        Save(form, dir, "05_変換定義_出力形式.png");
        form.MappingPage.SelectBottomTab(1);
        await Settle();
        Save(form, dir, "06_変換定義_コード変換表.png");
        await form.MappingPage.SaveAsync(false, "画面撮影");

        // ④ 出力
        form.Tabs.SelectedIndex = AppServices.TabExport;
        await form.ExportPage.SelectAsync(def.Name);
        form.ExportPage.SetFolder(Path.Combine(dir, "out"));
        await Settle(800);
        await form.ExportPage.RunForShotsAsync();
        await Settle();
        Save(form, dir, "07_出力.png");

        // ⑤ 履歴
        form.Tabs.SelectedIndex = AppServices.TabHistory;
        await form.HistoryPage.SearchAsync();
        await Settle();
        Save(form, dir, "08_履歴.png");
    }

    private static async Task Settle(int ms = 500)
    {
        for (int i = 0; i < ms / 50; i++)
        {
            Application.DoEvents();
            await Task.Delay(50);
        }
    }

    private static void Save(Form form, string dir, string name)
    {
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(Path.Combine(dir, name), ImageFormat.Png);
    }
}
