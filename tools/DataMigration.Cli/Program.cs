using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DataMigration.Core;
using DataMigration.Core.Analysis;
using DataMigration.Core.Data;
using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;
using DataMigration.Core.Samples;
using DataMigration.Core.Text;

// データ移行ツールのコマンドライン版（画面なしで①～⑤を実行・定期実行や検証用）
Console.OutputEncoding = Encoding.UTF8;
TextEncodings.EnsureRegistered();

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("""
        dmtool <コマンド> [オプション]

          init-db                                   管理DB（DataMigrationDb）とスキーマを作成
          gen-sample <フォルダー> [--customers N] [--orders N]
                                                    動作確認用の旧システム出力ファイルを作成
          import <ファイル> --table <名前> [--encoding 自動判定|UTF-8|Shift_JIS|EUC-JP]
                 [--delimiter , | \t] [--no-header] [--skip N] [--append] [--layout 固定長定義.json]
                                                    ① SQL Server（stg スキーマ）へ一括取込
          analyze <テーブル> [--limit N] [--csv 出力.csv] [--json 出力.json]
                                                    ② 構造解析
          mapping-new <テーブル> <定義名>            ② の結果から ③ 変換定義のひな形を作成して保存
          mapping-save <定義.json> [--comment 文]    ③ JSON の変換定義を保存（新しい版）
          mapping-show <定義名> [--version N]        ③ 変換定義を JSON で表示
          sample-mapping <元テーブル> <形式>          サンプル顧客マスタ用の定義を保存（形式: Delimited/FixedWidth/SharePointList/Dataverse/SqlTable/Json）
          export <定義名 or 定義.json> --out <フォルダー>
                                                    ④ 出力（SharePoint/Dataverse はスクリプト一式も作成）
          scripts <定義名 or 定義.json> --out <フォルダー>
                                                    ④ SharePoint/Dataverse の取込スクリプトだけ作成
          history [--kind 取込|解析|定義保存|出力] [--max N]
                                                    ⑤ 履歴一覧
        接続先は appsettings.json・%LOCALAPPDATA%\DataMigrationTool\settings.json・環境変数 DATAMIGRATION_CONNECTION の順に決まります。
        """);
    return 0;
}

var settings = AppSettings.Load();
var db = new SqlDb(settings.ConnectionString);
var cmd = args[0];
var rest = args.Skip(1).ToList();

string? Opt(string name)
{
    int i = rest.IndexOf(name);
    if (i < 0 || i + 1 >= rest.Count) return null;
    var v = rest[i + 1];
    rest.RemoveAt(i + 1);
    rest.RemoveAt(i);
    return v;
}
bool Flag(string name)
{
    int i = rest.IndexOf(name);
    if (i < 0) return false;
    rest.RemoveAt(i);
    return true;
}

try
{
    switch (cmd)
    {
        case "parse-bench":
        {
            // 解析だけの速度（取込の律速がどこかを切り分ける）
            var sw = Stopwatch.StartNew();
            using var src = RecordSource.Open(rest[0], SourceOptions.ForFile(rest[0]));
            long n = 0;
            while (src.Read()) n++;
            Console.WriteLine($"{n:N0} 行 {sw.Elapsed.TotalSeconds:F1} 秒 ({n / sw.Elapsed.TotalSeconds:N0} 行/秒)");
            return 0;
        }
        case "init-db":
        {
            await db.EnsureDatabaseAsync();
            Console.WriteLine($"OK: {await db.TestAsync()}");
            return 0;
        }
        case "gen-sample":
        {
            int customers = int.Parse(Opt("--customers") ?? "2000");
            int orders = int.Parse(Opt("--orders") ?? "50000");
            var folder = rest.FirstOrDefault() ?? "samples";
            var sw = Stopwatch.StartNew();
            foreach (var g in SampleDataGenerator.Generate(folder, customers, orders))
                Console.WriteLine($"{g.Description}: {g.Path}（{g.Rows:N0}行・{new FileInfo(g.Path).Length:N0}バイト）");
            Console.WriteLine($"所要 {sw.Elapsed.TotalSeconds:F1} 秒");
            return 0;
        }
        case "import":
        {
            var table = Opt("--table");
            var enc = Opt("--encoding");
            var delim = Opt("--delimiter");
            var skip = Opt("--skip");
            var layout = Opt("--layout");
            bool noHeader = Flag("--no-header");
            bool append = Flag("--append");
            var file = rest.FirstOrDefault() ?? throw new ArgumentException("ファイルを指定してください。");
            var o = SourceOptions.ForFile(file);
            if (layout != null) o = JsonSerializer.Deserialize<SourceOptions>(File.ReadAllText(layout), JsonDefaults.Options)!;
            if (enc != null) o.Encoding = enc;
            if (delim != null) o.Delimiter = delim == "\\t" ? "\t" : delim;
            if (skip != null) o.SkipLines = int.Parse(skip);
            if (noHeader) o.HasHeader = false;
            await db.EnsureDatabaseAsync();
            var svc = new ImportService(db);
            var last = DateTime.MinValue;
            var res = await svc.RunAsync(new ImportRequest
            {
                FilePath = file,
                Options = o,
                TargetTable = table ?? ColumnNames.TableNameFromFile(file),
                Mode = append ? LoadMode.Append : LoadMode.Recreate,
                BatchSize = settings.BatchSize,
            }, new Progress<ImportProgress>(p =>
            {
                if ((DateTime.Now - last).TotalSeconds < 1) return;
                last = DateTime.Now;
                Console.Error.Write($"\r  {p.Rows:N0} 行 {p.Fraction:P0} {p.RowsPerSecond:N0} 行/秒   ");
            }));
            Console.Error.WriteLine();
            Console.WriteLine($"[{res.Status}] {res.TargetTable} ← {file}");
            Console.WriteLine($"  行数 {res.Rows:N0} / 列数 {res.Columns} / 問題 {res.Issues:N0} / 文字コード {res.EncodingName} / {res.Elapsed.TotalSeconds:F1} 秒 ({res.Rows / Math.Max(0.001, res.Elapsed.TotalSeconds):N0} 行/秒)");
            Console.WriteLine($"  SHA-256 {res.Sha256}  履歴ID {res.JobId}");
            if (res.Message != null) Console.WriteLine($"  {res.Message}");
            return res.Status is ImportService.Status.Success or ImportService.Status.Warning ? 0 : 1;
        }
        case "analyze":
        {
            var limit = Opt("--limit");
            var csv = Opt("--csv");
            var json = Opt("--json");
            var table = rest.FirstOrDefault() ?? throw new ArgumentException("テーブルを指定してください。");
            var (p, id) = await new AnalysisService(db).AnalyzeTableAsync(table, limit == null ? null : long.Parse(limit));
            Console.WriteLine($"{p.Source}: {p.RowCount:N0} 行 / {p.Columns.Count} 列 / {p.ElapsedMs:N0} ms（解析ID {id}）");
            foreach (var c in p.Columns)
            {
                Console.WriteLine($"  {c.Ordinal,3} {c.Name,-16} {c.KindLabel,-4} {c.SqlType,-14} 空 {c.NullRate,6:P1} 種類 {(c.DistinctCapped ? ">" : "")}{c.DistinctCount,8:N0} 長さ {c.MinLength}-{c.MaxLength}{(c.IsKeyCandidate ? " [キー候補]" : "")}{(c.LooksLikeCode ? " [コード値]" : "")}");
                foreach (var n in c.Notes) Console.WriteLine($"        - {n}");
            }
            Console.WriteLine("所見:");
            foreach (var f in p.Findings) Console.WriteLine($"  ・{f}");
            Console.WriteLine(p.SuggestedDdl);
            if (csv != null) AnalysisService.ExportCsv(p, csv);
            if (json != null) File.WriteAllText(json, JsonSerializer.Serialize(p, JsonDefaults.Options), new UTF8Encoding(false));
            return 0;
        }
        case "mapping-new":
        {
            var table = rest.ElementAtOrDefault(0) ?? throw new ArgumentException("テーブルを指定してください。");
            var name = rest.ElementAtOrDefault(1) ?? throw new ArgumentException("定義名を指定してください。");
            var p = await new AnalysisService(db).LoadLatestAsync(table) ?? throw new InvalidOperationException("先に analyze を実行してください。");
            var def = MappingFactory.FromProfile(p, name);
            var (ver, _) = await new MappingRepository(db).SaveAsync(def, "解析結果から作成");
            Console.WriteLine($"保存しました: {name} 第{ver}版（{def.Fields.Count}項目）");
            return 0;
        }
        case "mapping-save":
        {
            var comment = Opt("--comment");
            var def = MappingRepository.FromJson(File.ReadAllText(rest[0]));
            var (ver, _) = await new MappingRepository(db).SaveAsync(def, comment);
            Console.WriteLine($"保存しました: {def.Name} 第{ver}版");
            return 0;
        }
        case "mapping-show":
        {
            var ver = Opt("--version");
            var r = await new MappingRepository(db).LoadAsync(rest[0], ver == null ? null : int.Parse(ver)) ?? throw new InvalidOperationException("定義がありません。");
            Console.WriteLine(MappingRepository.ToJson(r.Definition));
            return 0;
        }
        case "sample-mapping":
        {
            var fmt = Enum.Parse<OutputFormat>(rest[1], true);
            var def = SampleMappings.Customers(rest[0], fmt);
            var (ver, _) = await new MappingRepository(db).SaveAsync(def, "サンプル定義");
            Console.WriteLine($"保存しました: {def.Name} 第{ver}版");
            return 0;
        }
        case "export":
        case "scripts":
        {
            var outDir = Opt("--out") ?? throw new ArgumentException("--out を指定してください。");
            var key = rest.FirstOrDefault() ?? throw new ArgumentException("定義名か定義 JSON を指定してください。");
            MappingDefinition def;
            int? ver = null;
            long? verId = null;
            if (File.Exists(key)) def = MappingRepository.FromJson(File.ReadAllText(key));
            else
            {
                var r = await new MappingRepository(db).LoadAsync(key) ?? throw new InvalidOperationException($"定義「{key}」がありません。");
                (def, ver, verId) = (r.Definition, r.Version, r.VersionId);
            }
            if (cmd == "scripts")
            {
                foreach (var f in ExportService.GenerateScriptsOnly(def, outDir)) Console.WriteLine($"  {f.Path}（{f.Kind}）");
                return 0;
            }
            var last = DateTime.MinValue;
            var res = await new ExportService(db).RunAsync(new ExportRequest { Definition = def, MappingVersion = ver, MappingVersionId = verId, OutputFolder = outDir },
                new Progress<ExportProgress>(p =>
                {
                    if ((DateTime.Now - last).TotalSeconds < 1) return;
                    last = DateTime.Now;
                    Console.Error.Write($"\r  {p.SourceRows:N0}/{p.TotalRows:N0} 行  出力 {p.OutputRows:N0}  エラー {p.ErrorRows:N0}   ");
                }));
            Console.Error.WriteLine();
            Console.WriteLine($"[{res.Status}] {def.Name}{(ver.HasValue ? $" 第{ver}版" : "")} → {res.OutputTarget}");
            Console.WriteLine($"  元 {res.SourceRows:N0} = 出力 {res.OutputRows:N0} + 条件除外 {res.FilteredRows:N0} + 重複除外 {res.DuplicateRows:N0} + エラー {res.ErrorRows:N0}（照合 {(res.Reconciled(def.Output.ErrorRows) ? "一致" : "不一致")}）");
            foreach (var f in res.Files) Console.WriteLine($"  {f.Path}  {f.Size:N0}バイト  {f.Rows:N0}行  {f.Kind}  {f.Sha256[..Math.Min(16, f.Sha256.Length)]}…");
            if (res.ErrorFile != null) Console.WriteLine($"  エラー: {res.ErrorFile}");
            if (res.Message != null) Console.WriteLine($"  {res.Message}");
            Console.WriteLine($"  {res.Elapsed.TotalSeconds:F1} 秒 / 履歴ID {res.JobId}");
            return res.Status is ImportService.Status.Success or ImportService.Status.Warning ? 0 : 1;
        }
        case "history":
        {
            var kind = Opt("--kind");
            var max = Opt("--max");
            var list = await new HistoryRepository(db).SearchAsync(new HistoryFilter { Kind = kind, Max = int.Parse(max ?? "50") });
            foreach (var h in list)
                Console.WriteLine($"{h.At:yyyy/MM/dd HH:mm:ss} {h.Kind,-4} #{h.Id,-5} {h.Status,-4} {h.Target} | {h.Detail} | 件数 {h.Rows:N0} 問題 {h.Problems:N0}");
            return 0;
        }
        default:
            Console.Error.WriteLine($"不明なコマンドです: {cmd}（help で一覧）");
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"エラー: {ex.Message}");
    return 1;
}
