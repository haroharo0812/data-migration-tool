using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DataMigration.Core.Data;
using DataMigration.Core.Import;
using DataMigration.Core.Text;

namespace DataMigration.Core.Analysis;

public sealed record AnalysisProgress(long Rows, long TotalRows, TimeSpan Elapsed)
{
    public double Fraction => TotalRows > 0 ? Math.Min(1.0, (double)Rows / TotalRows) : 0;
}

/// <summary>
/// ② 移行を前提にしたデータ構造の解析。
/// 取り込んだテーブル（またはファイル）を全件なめて、列ごとの型・桁・NULL・一意性・文字種の問題を出す。
/// </summary>
public sealed class AnalysisService(SqlDb db)
{
    /// <summary>行の並びから解析する（ファイル・テスト・DB共通の本体）。</summary>
    public static TableProfile Profile(IReadOnlyList<string> columns, IEnumerable<string?[]> rows, string source,
        IProgress<AnalysisProgress>? progress = null, long totalRows = 0, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var profilers = columns.Select((c, i) => new ColumnProfiler(i + 1, c)).ToArray();
        long n = 0;
        foreach (var row in rows)
        {
            for (int i = 0; i < profilers.Length; i++) profilers[i].Add(i < row.Length ? row[i] : null);
            n++;
            if ((n & 0x3FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new AnalysisProgress(n, totalRows, sw.Elapsed));
            }
        }
        var tp = new TableProfile
        {
            Source = source,
            RowCount = n,
            AnalyzedAt = DateTime.Now,
            Columns = profilers.Select(p => p.Build()).ToList(),
        };
        tp.SuggestedDdl = BuildDdl(source, tp);
        tp.Findings = BuildFindings(tp);
        tp.ElapsedMs = sw.ElapsedMilliseconds;
        progress?.Report(new AnalysisProgress(n, Math.Max(n, totalRows), sw.Elapsed));
        return tp;
    }

    /// <summary>取込済みテーブルを解析し、結果を履歴に保存する。limit を指定すると先頭 N 件だけ見る。</summary>
    public async Task<(TableProfile Profile, long RunId)> AnalyzeTableAsync(string table, long? limit,
        IProgress<AnalysisProgress>? progress = null, CancellationToken ct = default)
    {
        var (schema, name) = ColumnNames.SplitTable(table);
        await using var cn = await db.OpenAsync(ct).ConfigureAwait(false);
        var cols = (await ImportService.GetColumnsAsync(cn, schema, name, ct).ConfigureAwait(false))
            .Where(c => !ColumnNames.IsSystemColumn(c)).ToList();
        if (cols.Count == 0) throw new InvalidOperationException($"テーブル {schema}.{name} が見つからないか、列がありません。");

        long total;
        await using (var cnt = SqlDb.Command(cn, $"SELECT COUNT_BIG(*) FROM {ColumnNames.QuoteTable(table)}", null))
            total = Convert.ToInt64(await cnt.ExecuteScalarAsync(ct).ConfigureAwait(false));
        if (limit.HasValue) total = Math.Min(total, limit.Value);

        var all = await ImportService.GetColumnsAsync(cn, schema, name, ct).ConfigureAwait(false);
        var order = all.Contains(ColumnNames.RowNo, StringComparer.OrdinalIgnoreCase) ? $" ORDER BY {ColumnNames.Quote(ColumnNames.RowNo)}" : "";
        var top = limit.HasValue ? $"TOP ({limit.Value}) " : "";
        // 型が文字列でないテーブル（出力先に作ったテーブルなど）も解析できるよう文字列にそろえる
        var select = string.Join(", ", cols.Select(c => $"CONVERT(NVARCHAR(MAX), {ColumnNames.Quote(c)}, 121)"));
        await using var cmd = SqlDb.Command(cn, $"SELECT {top}{select} FROM {ColumnNames.QuoteTable(table)}{order}", null);
        await using var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);

        IEnumerable<string?[]> Rows()
        {
            while (r.Read())
            {
                var arr = new string?[cols.Count];
                for (int i = 0; i < cols.Count; i++) arr[i] = r.IsDBNull(i) ? null : r.GetString(i);
                yield return arr;
            }
        }

        var profile = Profile(cols, Rows(), $"{schema}.{name}", progress, total, ct);
        profile.SampleLimit = limit;
        long runId = await SaveAsync(profile, ct).ConfigureAwait(false);
        return (profile, runId);
    }

    /// <summary>取り込む前にファイルを直接解析する（履歴には残さない）。</summary>
    public static TableProfile AnalyzeFile(string path, SourceOptions options, long? limit = null,
        IProgress<AnalysisProgress>? progress = null, CancellationToken ct = default)
    {
        using var src = RecordSource.Open(path, options);
        IEnumerable<string?[]> Rows()
        {
            long n = 0;
            while ((!limit.HasValue || n < limit.Value) && src.Read())
            {
                n++;
                yield return src.Current;
            }
        }
        var p = Profile(src.ColumnNames, Rows(), Path.GetFileName(path), progress, 0, ct);
        p.SampleLimit = limit;
        return p;
    }

    private async Task<long> SaveAsync(TableProfile p, CancellationToken ct)
    {
        return await db.ScalarAsync<long>("""
            INSERT dm.AnalysisRun (RunAt, TableName, TotalRows, ColumnCount, SampleLimit, ElapsedMs, ResultJson, UserName)
            OUTPUT INSERTED.Id
            VALUES (SYSDATETIME(), @t, @rows, @cols, @limit, @ms, @json, @user)
            """,
            new { t = p.Source, rows = p.RowCount, cols = p.Columns.Count, limit = p.SampleLimit, ms = p.ElapsedMs, json = JsonSerializer.Serialize(p, JsonDefaults.Compact), user = Environment.UserName },
            ct).ConfigureAwait(false);
    }

    public async Task<TableProfile?> LoadRunAsync(long runId, CancellationToken ct = default)
    {
        var json = await db.ScalarAsync<string>("SELECT ResultJson FROM dm.AnalysisRun WHERE Id = @id", new { id = runId }, ct).ConfigureAwait(false);
        return json == null ? null : JsonSerializer.Deserialize<TableProfile>(json, JsonDefaults.Options);
    }

    /// <summary>直近の解析結果（テーブル名で）。変換定義の作成に使う。</summary>
    public async Task<TableProfile?> LoadLatestAsync(string table, CancellationToken ct = default)
    {
        var (s, n) = ColumnNames.SplitTable(table);
        var json = await db.ScalarAsync<string>("SELECT TOP 1 ResultJson FROM dm.AnalysisRun WHERE TableName = @t ORDER BY Id DESC",
            new { t = $"{s}.{n}" }, ct).ConfigureAwait(false);
        return json == null ? null : JsonSerializer.Deserialize<TableProfile>(json, JsonDefaults.Options);
    }

    internal static string BuildDdl(string source, TableProfile p)
    {
        var (_, name) = ColumnNames.SplitTable(source);
        var sb = new StringBuilder();
        sb.AppendLine($"-- {source} の解析結果から作成した移行先テーブル案（{p.RowCount:N0} 行を解析）");
        sb.AppendLine($"CREATE TABLE [dbo].{ColumnNames.Quote(name)} (");
        var lines = new List<string>();
        foreach (var c in p.Columns)
        {
            var nullable = c.NullCount == 0 && c.NonNullCount > 0 ? "NOT NULL" : "NULL";
            lines.Add($"    {ColumnNames.Quote(c.Name)} {c.SqlType} {nullable}");
        }
        var key = p.Columns.FirstOrDefault(c => c.IsKeyCandidate);
        if (key != null) lines.Add($"    CONSTRAINT {ColumnNames.Quote("PK_" + name)} PRIMARY KEY ({ColumnNames.Quote(key.Name)})");
        sb.AppendLine(string.Join(",\n", lines));
        sb.AppendLine(");");
        return sb.ToString();
    }

    private static List<string> BuildFindings(TableProfile p)
    {
        var f = new List<string>();
        var keys = p.KeyCandidates;
        f.Add(keys.Count > 0 ? $"キー候補（空が無く一意）: {string.Join(", ", keys)}" : "単独で一意になる列がありません。複合キーか、移行先で採番が必要です");
        var empty = p.Columns.Where(c => c.Kind == InferredKind.Empty).Select(c => c.Name).ToList();
        if (empty.Count > 0) f.Add($"全件空の列: {string.Join(", ", empty)}");
        var codes = p.Columns.Where(c => c.LooksLikeCode).Select(c => $"{c.Name}({c.DistinctCount}種)").ToList();
        if (codes.Count > 0) f.Add($"コード値の可能性がある列: {string.Join(", ", codes)}");
        var notSjis = p.Columns.Where(c => c.NotSjisCount > 0).Select(c => c.Name).ToList();
        if (notSjis.Count > 0) f.Add($"Shift_JIS で出力すると失われる文字を含む列: {string.Join(", ", notSjis)}");
        var vendor = p.Columns.Where(c => c.VendorCharCount > 0).Select(c => c.Name).ToList();
        if (vendor.Count > 0) f.Add($"機種依存文字を含む列: {string.Join(", ", vendor)}");
        var lz = p.Columns.Where(c => c.LeadingZeroCount > 0).Select(c => c.Name).ToList();
        if (lz.Count > 0) f.Add($"先頭ゼロを保持すべき列: {string.Join(", ", lz)}");
        var dates = p.Columns.Where(c => c.Kind is InferredKind.Date or InferredKind.DateTime).Select(c => $"{c.Name}({c.DateFormat})").ToList();
        if (dates.Count > 0) f.Add($"日付列と入力書式: {string.Join(", ", dates)}");
        return f;
    }

    /// <summary>解析結果を CSV（Excel で開ける UTF-8 BOM 付き）にする。</summary>
    public static void ExportCsv(TableProfile p, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        string Q(object? v)
        {
            var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        w.WriteLine(string.Join(",", new[] { "No", "列名", "推定型", "SQL型", "入力書式", "件数", "空件数", "空率", "ユニーク数", "最小長", "最大長", "最大バイト(SJIS)", "最大バイト(UTF-8)", "最小値", "最大値", "キー候補", "コード値候補", "注意事項" }.Select(Q)));
        foreach (var c in p.Columns)
        {
            w.WriteLine(string.Join(",", new object?[]
            {
                c.Ordinal, c.Name, c.KindLabel, c.SqlType, c.DateFormat, c.Total, c.NullCount, c.NullRate.ToString("P1"),
                c.DistinctCapped ? $"{c.DistinctCount}以上" : c.DistinctCount.ToString(), c.MinLength, c.MaxLength, c.MaxBytesSjis, c.MaxBytesUtf8,
                c.MinValue, c.MaxValue, c.IsKeyCandidate ? "○" : "", c.LooksLikeCode ? "○" : "", string.Join(" / ", c.Notes),
            }.Select(Q)));
        }
    }
}
