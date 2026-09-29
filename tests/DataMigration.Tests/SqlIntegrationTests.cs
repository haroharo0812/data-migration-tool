using System.Text;
using DataMigration.Core.Analysis;
using DataMigration.Core.Data;
using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;
using DataMigration.Core.Samples;
using DataMigration.Core.Text;
using Microsoft.Data.SqlClient;

namespace DataMigration.Tests;

/// <summary>テスト専用DB（DataMigrationDb_Test）を作って①～⑤を通しで確かめる。SQL Server が無ければスキップ。</summary>
public sealed class SqlFixture : IAsyncLifetime
{
    public SqlDb? Db { get; private set; }
    public string? SkipReason { get; private set; }
    public TempDir Temp { get; } = new();

    public async Task InitializeAsync()
    {
        TextEncodings.EnsureRegistered();
        var cs = Environment.GetEnvironmentVariable("DATAMIGRATION_TEST_CONNECTION")
                 ?? "Server=.\\SQLEXPRESS;Database=DataMigrationDb_Test;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;";
        try
        {
            var master = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master", ConnectTimeout = 60 };
            await using (var cn = new SqlConnection(master.ConnectionString))
            {
                await cn.OpenAsync();
                await using var cmd = cn.CreateCommand();
                cmd.CommandText = "IF DB_ID(N'DataMigrationDb_Test') IS NOT NULL BEGIN ALTER DATABASE DataMigrationDb_Test SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE DataMigrationDb_Test; END";
                await cmd.ExecuteNonQueryAsync();
            }
            Db = new SqlDb(cs);
            await Db.EnsureDatabaseAsync();
        }
        catch (SqlException ex)
        {
            SkipReason = "SQL Server に接続できません: " + ex.Message;
        }
    }

    public Task DisposeAsync()
    {
        Temp.Dispose();
        SqlConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}

[CollectionDefinition("sql")]
public class SqlCollection : ICollectionFixture<SqlFixture>;

[Collection("sql")]
public class SqlIntegrationTests(SqlFixture fx)
{
    private SqlDb Db
    {
        get
        {
            Skip.If(fx.SkipReason != null, fx.SkipReason);
            return fx.Db!;
        }
    }

    private async Task<ImportResult> ImportSampleCustomersAsync(string table, int count = 500)
    {
        var path = Path.Combine(fx.Temp.Path, table + ".csv");
        SampleDataGenerator.Customers(path, count, new Random(7));
        return await new ImportService(Db).RunAsync(new ImportRequest { FilePath = path, Options = new SourceOptions(), TargetTable = table });
    }

    [SkippableFact]
    public async Task 取込から解析と定義と出力と履歴まで通す()
    {
        var db = Db;
        var imp = await ImportSampleCustomersAsync("通し_顧客", 1000);
        Assert.Equal(ImportService.Status.Warning, imp.Status); // 列数不足の行（997行目）を含む
        Assert.Equal(1000, imp.Rows);
        Assert.Equal(1, imp.Issues);
        Assert.Equal(TextEncodings.ShiftJis, imp.EncodingName);
        Assert.Equal(1000L, await db.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM stg.[通し_顧客]"));
        // 取り込んだ値はファイルのとおり（Shift_JIS・囲み内改行・機種依存文字）
        Assert.Equal("000001", await db.ScalarAsync<string>("SELECT [顧客CD] FROM stg.[通し_顧客] WHERE _RowNo = 1"));
        Assert.True(await db.ScalarAsync<int>("SELECT COUNT(*) FROM stg.[通し_顧客] WHERE [備考] LIKE N'%' + CHAR(10) + N'%'") > 0);
        Assert.True(await db.ScalarAsync<int>("SELECT COUNT(*) FROM stg.[通し_顧客] WHERE [顧客名] LIKE N'%㈱%'") > 0);

        var (profile, runId) = await new AnalysisService(db).AnalyzeTableAsync("通し_顧客", null);
        Assert.True(runId > 0);
        Assert.Equal(1000, profile.RowCount);
        Assert.Contains("顧客CD", profile.KeyCandidates);
        Assert.Equal("yyyyMMdd", profile.Columns.Single(c => c.Name == "登録日").DateFormat);
        Assert.Equal("和暦", profile.Columns.Single(c => c.Name == "担当者生年月日").DateFormat);
        Assert.NotNull(await new AnalysisService(db).LoadLatestAsync("stg.通し_顧客"));

        var repo = new MappingRepository(db);
        var def = SampleMappings.Customers("stg.通し_顧客", OutputFormat.Delimited);
        def.Name = "通し_CSV";
        var (v1, _) = await repo.SaveAsync(def, "初版");
        def.Description = "変更";
        var (v2, vid2) = await repo.SaveAsync(def, "説明を変更");
        Assert.Equal((1, 2), (v1, v2));
        Assert.Equal(2, (await repo.VersionsAsync("通し_CSV")).Count);
        Assert.NotEqual("変更", (await repo.LoadAsync("通し_CSV", 1))!.Value.Definition.Description); // 第1版は変更前のまま

        var outDir = Path.Combine(fx.Temp.Path, "out");
        var res = await new ExportService(db).RunAsync(new ExportRequest { Definition = def, MappingVersion = v2, MappingVersionId = vid2, OutputFolder = outDir });
        Assert.Equal(ImportService.Status.Success, res.Status);
        Assert.True(res.Reconciled(def.Output.ErrorRows));
        Assert.Equal(1000, res.SourceRows);
        Assert.True(res.FilteredRows > 0);
        var lines = File.ReadAllLines(res.Files[0].Path, Encoding.UTF8);
        Assert.Equal("顧客コード,顧客名,顧客名カナ,郵便番号,住所,電話番号,取引区分,与信限度額,登録日,最終取引日,担当者生年月日,備考", lines[0].TrimStart('﻿'));
        Assert.StartsWith("000001,", lines[1]);
        Assert.Equal(64, res.Files[0].Sha256.Length);

        var hist = await new HistoryRepository(db).SearchAsync(new HistoryFilter());
        Assert.Contains(hist, h => h.Kind == "取込" && h.Target == "stg.通し_顧客");
        Assert.Contains(hist, h => h.Kind == "解析" && h.Id == runId);
        Assert.Contains(hist, h => h.Kind == "定義保存" && h.Target == "通し_CSV");
        Assert.Contains(hist, h => h.Kind == "出力" && h.Id == res.JobId && h.Rows == res.OutputRows);
        var (fields, problems) = await new HistoryRepository(db).DetailAsync("取込", imp.JobId);
        Assert.Contains(fields, f => f.Key == "SHA-256" && f.Value == imp.Sha256);
        Assert.Equal(1, problems!.Rows.Count);
        var json = await new HistoryRepository(db).ExportDefinitionJsonAsync(res.JobId);
        Assert.Contains("通し_CSV", json);
    }

    [SkippableFact]
    public async Task 追記は行番号を続け列幅を広げる()
    {
        var db = Db;
        var p1 = fx.Temp.File("app1.csv", "CD,名前\n1,a\n2,b\n");
        var p2 = fx.Temp.File("app2.csv", "CD,名前\n3," + new string('x', 120) + "\n");
        var svc = new ImportService(db);
        await svc.RunAsync(new ImportRequest { FilePath = p1, Options = new SourceOptions(), TargetTable = "追記" });
        var r = await svc.RunAsync(new ImportRequest { FilePath = p2, Options = new SourceOptions(), TargetTable = "追記", Mode = LoadMode.Append });
        Assert.Equal(ImportService.Status.Success, r.Status);
        Assert.Equal(3L, await db.ScalarAsync<long>("SELECT MAX(_RowNo) FROM stg.[追記]"));
        Assert.Equal(120, await db.ScalarAsync<int>("SELECT LEN([名前]) FROM stg.[追記] WHERE _RowNo = 3"));
    }

    [SkippableFact]
    public async Task 列が足りない追記は失敗し今回分だけ取り消す()
    {
        var db = Db;
        var svc = new ImportService(db);
        await svc.RunAsync(new ImportRequest { FilePath = fx.Temp.File("x1.csv", "CD\n1\n"), Options = new SourceOptions(), TargetTable = "追記NG" });
        var r = await svc.RunAsync(new ImportRequest { FilePath = fx.Temp.File("x2.csv", "CD,別列\n2,z\n"), Options = new SourceOptions(), TargetTable = "追記NG", Mode = LoadMode.Append });
        Assert.Equal(ImportService.Status.Failed, r.Status);
        Assert.Contains("別列", r.Message);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM stg.[追記NG]"));
    }

    [SkippableFact]
    public async Task 中止すると作りかけのテーブルを消す()
    {
        var db = Db;
        var path = Path.Combine(fx.Temp.Path, "big.tsv");
        SampleDataGenerator.Orders(path, 300_000, 100, new Random(3));
        using var cts = new CancellationTokenSource();
        var progress = new Progress<ImportProgress>(p => { if (p.Rows > 0) cts.Cancel(); });
        var r = await new ImportService(db).RunAsync(new ImportRequest { FilePath = path, Options = SourceOptions.ForFile(path), TargetTable = "中止", BatchSize = 5000 }, progress, cts.Token);
        Assert.Equal(ImportService.Status.Canceled, r.Status);
        Assert.Equal(0, await db.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = N'中止'"));
        var hist = await new HistoryRepository(db).SearchAsync(new HistoryFilter { Kind = "取込" });
        Assert.Contains(hist, h => h.Id == r.JobId && h.Status == ImportService.Status.Canceled);
    }

    [SkippableFact]
    public async Task 型付きのSQLテーブルへ出力しエラー行を記録する()
    {
        var db = Db;
        await ImportSampleCustomersAsync("SQL出力元", 300);
        var def = SampleMappings.Customers("stg.SQL出力元", OutputFormat.SqlTable);
        def.Output.TargetTable = "out.顧客_test";
        def.Filters.Clear();                     // 列数不足の行も対象にする
        def.Fields[9].Required = true;            // 最終取引日が空の行（約1/8）はエラー
        var res = await new ExportService(db).RunAsync(new ExportRequest { Definition = def });
        Assert.Equal(ImportService.Status.Warning, res.Status);
        Assert.True(res.Reconciled(def.Output.ErrorRows));
        Assert.Equal(300, res.SourceRows);
        Assert.Equal(res.OutputRows, await db.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM [out].[顧客_test]"));
        Assert.Equal("date", await db.ScalarAsync<string>("SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'out.顧客_test') AND name = N'登録日'"));
        Assert.Equal("bigint", await db.ScalarAsync<string>("SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'out.顧客_test') AND name = N'与信限度額'"));
        var (_, problems) = await new HistoryRepository(db).DetailAsync("出力", res.JobId);
        Assert.Equal(res.ErrorRows, problems!.Rows.Count);
    }

    [SkippableFact]
    public async Task Dataverse形式はCSVとスクリプトと手順書を出す()
    {
        var db = Db;
        await ImportSampleCustomersAsync("DV元", 200);
        var def = SampleMappings.Customers("stg.DV元", OutputFormat.Dataverse);
        var res = await new ExportService(db).RunAsync(new ExportRequest { Definition = def, OutputFolder = Path.Combine(fx.Temp.Path, "dv") });
        Assert.Equal(ImportService.Status.Success, res.Status);
        Assert.Equal(["データ", "テーブル・列の作成とデータ登録を行う PowerShell スクリプト（Dataverse Web API）", "作成する列の一覧（確認用）", "実行手順書"], res.Files.Select(f => f.Kind));
        var ps = File.ReadAllText(res.Files[1].Path);
        Assert.Contains("$TableSchemaName = 'new_customer'", ps);
        Assert.Contains("Choices = @('一般', '特約店', '代理店', '休眠')", ps);
        var html = File.ReadAllText(res.Files[3].Path);
        Assert.Contains("target=\"_blank\" rel=\"noopener\"", html);
    }

    [SkippableFact]
    public async Task プレビューは抽出条件とエラーを反映する()
    {
        var db = Db;
        await ImportSampleCustomersAsync("プレビュー元", 100);
        var def = SampleMappings.Customers("stg.プレビュー元", OutputFormat.Delimited);
        var pr = await new ExportService(db).PreviewAsync(def, 20);
        Assert.Equal(20, pr.Rows.Count);
        Assert.Equal(100, pr.TotalSourceRows);
        Assert.All(pr.Rows, r => Assert.Equal("0", r.Source[Array.IndexOf(pr.SourceColumns.ToArray(), "削除ﾌﾗｸﾞ")]));
    }

    [SkippableFact]
    public async Task 定義の削除は一覧から外すだけで版は残す()
    {
        var db = Db;
        var repo = new MappingRepository(db);
        var def = new MappingDefinition { Name = "削除テスト", SourceTable = "stg.x", Fields = [new() { Name = "a", Source = "a" }] };
        var (_, vid) = await repo.SaveAsync(def, null);
        await repo.DeleteAsync("削除テスト");
        Assert.DoesNotContain(await repo.ListAsync(), m => m.Name == "削除テスト");
        Assert.NotNull(await repo.LoadVersionByIdAsync(vid));
    }

    [SkippableFact]
    public async Task 管理用スキーマは何度流しても壊れない()
    {
        var db = Db;
        await db.EnsureDatabaseAsync();
        await db.EnsureDatabaseAsync();
        Assert.Equal(7, await db.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dm')"));
    }

    [SkippableFact]
    public async Task 管理用テーブルは削除できない()
    {
        var db = Db;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ImportService(db).DropTableAsync("dm.ImportJob"));
    }
}
