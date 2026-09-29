using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DataMigration.Core.Data;
using DataMigration.Core.Text;
using Microsoft.Data.SqlClient;

namespace DataMigration.Core.Import;

public enum LoadMode
{
    /// <summary>既存テーブルを削除して作り直す。</summary>
    Recreate,
    /// <summary>既存テーブルに追記する（列構成が同じであること）。</summary>
    Append,
}

public sealed class ImportRequest
{
    public required string FilePath { get; init; }
    public required SourceOptions Options { get; init; }
    /// <summary>取込先テーブル（stg スキーマ既定）。</summary>
    public required string TargetTable { get; init; }
    public LoadMode Mode { get; init; } = LoadMode.Recreate;
    public int BatchSize { get; init; } = 10000;
    /// <summary>取込時の問題（列数不一致など）を履歴に残す上限件数。</summary>
    public int MaxIssuesToKeep { get; init; } = 10000;
}

public sealed record ImportProgress(long Rows, long BytesRead, long TotalBytes, double RowsPerSecond, TimeSpan Elapsed)
{
    public double Fraction => TotalBytes > 0 ? Math.Min(1.0, (double)BytesRead / TotalBytes) : 0;
}

public sealed class ImportResult
{
    public long JobId { get; set; }
    public string Status { get; set; } = "";
    public string TargetTable { get; set; } = "";
    public long Rows { get; set; }
    public long Issues { get; set; }
    public int Columns { get; set; }
    public string EncodingName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// ① 大容量ファイルの一括インポート。
/// ファイルを逐次読みしながら SqlBulkCopy で stg スキーマのテーブルへ流し込む（全件をメモリに載せない）。
/// 列はすべて NVARCHAR(MAX) の「生データ」として入れ、型の判断は②の構造解析に任せる。
/// </summary>
public sealed class ImportService(SqlDb db)
{
    public static class Status
    {
        public const string Running = "実行中";
        public const string Success = "成功";
        public const string Warning = "警告あり";
        public const string Failed = "失敗";
        public const string Canceled = "中止";
    }

    public async Task<ImportResult> RunAsync(ImportRequest req, IProgress<ImportProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var fi = new FileInfo(req.FilePath);
        if (!fi.Exists) throw new FileNotFoundException("ファイルが見つかりません。", req.FilePath);

        var table = ColumnNames.QuoteTable(req.TargetTable);
        var (schema, tableName) = ColumnNames.SplitTable(req.TargetTable);
        var result = new ImportResult { TargetTable = $"{schema}.{tableName}" };
        var issues = new List<(long Line, string Reason, string? Raw)>();
        long issueCount = 0;

        using var src = RecordSource.Open(req.FilePath, req.Options);
        result.EncodingName = src.EncodingName;
        result.Columns = src.ColumnNames.Count;

        var jobId = await InsertJobAsync(req, result, fi.Length, ct).ConfigureAwait(false);
        result.JobId = jobId;

        long rowNoStart = 0;
        bool created = false;
        // 行を入れ始めてから失敗したときだけ取り消す（検証で止まったときに既存データを消さないため）
        bool loadStarted = false;
        try
        {
            await using var cn = await db.OpenAsync(ct).ConfigureAwait(false);
            await EnsureSchemaAsync(cn, schema, ct).ConfigureAwait(false);
            bool exists = await TableExistsAsync(cn, schema, tableName, ct).ConfigureAwait(false);

            if (exists && req.Mode == LoadMode.Recreate)
            {
                await ExecAsync(cn, $"DROP TABLE {table}", ct).ConfigureAwait(false);
                exists = false;
            }
            // 列の幅を決めるため先に全件の最大長を測る（解析は高速なので、NVARCHAR(MAX) で入れるより大幅に速い）
            var widths = ScanMaxLengths(req.FilePath, req.Options, src.ColumnNames.Count, ct);
            if (!exists)
            {
                await ExecAsync(cn, BuildCreateTable(table, src.ColumnNames, widths), ct).ConfigureAwait(false);
                created = true;
            }
            else
            {
                var existing = await GetColumnsAsync(cn, schema, tableName, ct).ConfigureAwait(false);
                var missing = src.ColumnNames.Where(c => !existing.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                if (missing.Count > 0)
                    throw new InvalidOperationException($"追記先テーブルに無い列があります: {string.Join(", ", missing)}");
                await WidenColumnsAsync(cn, schema, tableName, src.ColumnNames, widths, ct).ConfigureAwait(false);
                await using var cmd = SqlDb.Command(cn, $"SELECT ISNULL(MAX({ColumnNames.Quote(ColumnNames.RowNo)}), 0) FROM {table}", null);
                rowNoStart = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            }

            var reader = new RecordDataReader(src, rowNoStart, (line, reason, raw) =>
            {
                issueCount++;
                if (issues.Count < req.MaxIssuesToKeep) issues.Add((line, reason, raw));
            }, ct);

            using var bulk = new SqlBulkCopy(cn, SqlBulkCopyOptions.TableLock, null)
            {
                DestinationTableName = table,
                BatchSize = req.BatchSize,
                BulkCopyTimeout = 0,
                EnableStreaming = true,
                NotifyAfter = Math.Max(1000, req.BatchSize / 2),
            };
            for (int i = 0; i < reader.FieldCount; i++) bulk.ColumnMappings.Add(i, reader.GetName(i));
            bulk.ColumnOrderHints.Add(ColumnNames.RowNo, SortOrder.Ascending);
            bulk.SqlRowsCopied += (_, e) =>
            {
                if (ct.IsCancellationRequested) e.Abort = true;
                var el = sw.Elapsed;
                progress?.Report(new ImportProgress(e.RowsCopied, src.BytesRead, src.TotalBytes, e.RowsCopied / Math.Max(0.001, el.TotalSeconds), el));
            };

            loadStarted = true;
            await bulk.WriteToServerAsync(reader, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            result.Rows = reader.RowsRead;
            result.Issues = issueCount;
            result.Sha256 = src.Sha256;
            result.Status = issueCount > 0 ? Status.Warning : Status.Success;
            result.Message = issueCount > 0 ? $"列数不一致などの問題が {issueCount:N0} 件ありました（行は取り込み済み）。" : null;
            progress?.Report(new ImportProgress(result.Rows, src.TotalBytes, src.TotalBytes, result.Rows / Math.Max(0.001, sw.Elapsed.TotalSeconds), sw.Elapsed));
        }
        catch (Exception ex) when (ex is OperationCanceledException || (ex is SqlException or InvalidOperationException && ct.IsCancellationRequested))
        {
            result.Status = Status.Canceled;
            result.Message = "利用者が中止しました。途中まで入れた行は取り消しました。";
            if (created || loadStarted) await RollbackPartialAsync(table, created, rowNoStart).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result.Status = Status.Failed;
            result.Message = ex.Message;
            if (created || loadStarted) await RollbackPartialAsync(table, created, rowNoStart).ConfigureAwait(false);
        }
        finally
        {
            result.Elapsed = sw.Elapsed;
            if (result.Sha256.Length == 0 && result.Status is Status.Success or Status.Warning) result.Sha256 = src.Sha256;
            await FinishJobAsync(result, issues).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>失敗・中止時は、作り直しならテーブルごと、追記なら今回分の行だけを消す。</summary>
    private async Task RollbackPartialAsync(string table, bool created, long rowNoStart)
    {
        try
        {
            if (created) await db.ExecuteAsync($"IF OBJECT_ID(N'{table.Replace("'", "''")}') IS NOT NULL DROP TABLE {table}").ConfigureAwait(false);
            else await db.ExecuteAsync($"DELETE FROM {table} WHERE {ColumnNames.Quote(ColumnNames.RowNo)} > @start", new { start = rowNoStart }).ConfigureAwait(false);
        }
        catch (SqlException)
        {
            // 後始末の失敗は履歴のメッセージで分かれば十分
        }
    }

    /// <summary>ファイルを1回なめて列ごとの最大文字数を返す。</summary>
    internal static int[] ScanMaxLengths(string path, SourceOptions options, int columns, CancellationToken ct)
    {
        var max = new int[columns];
        using var src = RecordSource.Open(path, options);
        long n = 0;
        while (src.Read())
        {
            var cur = src.Current;
            for (int i = 0; i < max.Length && i < cur.Length; i++)
            {
                var v = cur[i];
                if (v != null && v.Length > max[i]) max[i] = v.Length;
            }
            if ((++n & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
        }
        return max;
    }

    /// <summary>列の型。4000文字以下は NVARCHAR(n)（50単位で切り上げ）、超える列だけ NVARCHAR(MAX)。</summary>
    internal static string StagingType(int maxLength) =>
        maxLength > 4000 ? "NVARCHAR(MAX)" : $"NVARCHAR({Math.Min(4000, Math.Max(50, (maxLength + 49) / 50 * 50))})";

    /// <summary>追記時、今回のデータが既存の列幅を超えるなら先に広げる。</summary>
    private static async Task WidenColumnsAsync(SqlConnection cn, string schema, string table, IReadOnlyList<string> names, int[] widths, CancellationToken ct)
    {
        await using var cmd = SqlDb.Command(cn, """
            SELECT c.name, c.max_length FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @s AND t.name = @t
            """, new { s = schema, t = table });
        var current = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false)) current[r.GetString(0)] = r.GetInt16(1);
        }
        for (int i = 0; i < names.Count; i++)
        {
            if (!current.TryGetValue(names[i], out var bytes)) continue;
            int chars = bytes == -1 ? int.MaxValue : bytes / 2;
            if (widths[i] <= chars) continue;
            await ExecAsync(cn, $"ALTER TABLE {ColumnNames.Quote(schema)}.{ColumnNames.Quote(table)} ALTER COLUMN {ColumnNames.Quote(names[i])} {StagingType(widths[i])} NULL", ct).ConfigureAwait(false);
        }
    }

    internal static string BuildCreateTable(string quotedTable, IReadOnlyList<string> columns, int[]? widths = null)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(quotedTable).AppendLine(" (");
        sb.Append("    ").Append(ColumnNames.Quote(ColumnNames.RowNo)).AppendLine(" BIGINT NOT NULL,");
        sb.Append("    ").Append(ColumnNames.Quote(ColumnNames.SourceLine)).AppendLine(" BIGINT NOT NULL,");
        for (int i = 0; i < columns.Count; i++)
        {
            var type = widths == null ? "NVARCHAR(MAX)" : StagingType(widths[i]);
            sb.Append("    ").Append(ColumnNames.Quote(columns[i])).Append(' ').Append(type).AppendLine(" NULL,");
        }
        var pk = "PK_" + Guid.NewGuid().ToString("N")[..12];
        sb.Append("    CONSTRAINT ").Append(pk).Append(" PRIMARY KEY CLUSTERED (").Append(ColumnNames.Quote(ColumnNames.RowNo)).AppendLine(")");
        sb.Append(')');
        return sb.ToString();
    }

    private static async Task EnsureSchemaAsync(SqlConnection cn, string schema, CancellationToken ct)
    {
        await using var cmd = SqlDb.Command(cn,
            "IF SCHEMA_ID(@s) IS NULL BEGIN DECLARE @sql NVARCHAR(400) = N'CREATE SCHEMA ' + QUOTENAME(@s); EXEC(@sql); END",
            new { s = schema });
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<bool> TableExistsAsync(SqlConnection cn, string schema, string table, CancellationToken ct)
    {
        await using var cmd = SqlDb.Command(cn, "SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @s AND t.name = @t", new { s = schema, t = table });
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    internal static async Task<List<string>> GetColumnsAsync(SqlConnection cn, string schema, string table, CancellationToken ct)
    {
        await using var cmd = SqlDb.Command(cn,
            "SELECT c.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @s AND t.name = @t ORDER BY c.column_id",
            new { s = schema, t = table });
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<string>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(r.GetString(0));
        return list;
    }

    private static async Task ExecAsync(SqlConnection cn, string sql, CancellationToken ct)
    {
        await using var cmd = SqlDb.Command(cn, sql, null);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<long> InsertJobAsync(ImportRequest req, ImportResult r, long size, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(req.Options, JsonDefaults.Options);
        return await db.ScalarAsync<long>("""
            INSERT dm.ImportJob (StartedAt, Status, SourcePath, FileSize, EncodingName, OptionsJson, TargetTable, LoadMode, ColumnCount, UserName, MachineName)
            OUTPUT INSERTED.Id
            VALUES (SYSDATETIME(), @status, @path, @size, @enc, @json, @table, @mode, @cols, @user, @machine)
            """,
            new
            {
                status = Status.Running,
                path = Path.GetFullPath(req.FilePath),
                size,
                enc = r.EncodingName,
                json,
                table = r.TargetTable,
                mode = req.Mode == LoadMode.Recreate ? "作り直す" : "追記",
                cols = r.Columns,
                user = Environment.UserName,
                machine = Environment.MachineName,
            }, ct).ConfigureAwait(false);
    }

    private async Task FinishJobAsync(ImportResult r, List<(long Line, string Reason, string? Raw)> issues)
    {
        await using var cn = await db.OpenAsync().ConfigureAwait(false);
        await using (var cmd = SqlDb.Command(cn, """
            UPDATE dm.ImportJob SET FinishedAt = SYSDATETIME(), Status = @status, TotalRows = @rows, IssueCount = @issues,
                   ElapsedMs = @ms, Message = @msg, FileSha256 = NULLIF(@sha, '')
            WHERE Id = @id
            """, new { status = r.Status, rows = r.Rows, issues = r.Issues, ms = (long)r.Elapsed.TotalMilliseconds, msg = r.Message, sha = r.Sha256, id = r.JobId }))
        {
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        if (issues.Count == 0) return;

        var dt = new System.Data.DataTable();
        dt.Columns.Add("JobId", typeof(long));
        dt.Columns.Add("LineNumber", typeof(long));
        dt.Columns.Add("Reason", typeof(string));
        dt.Columns.Add("RawText", typeof(string));
        foreach (var (line, reason, raw) in issues) dt.Rows.Add(r.JobId, line, Cut(reason, 400), raw == null ? DBNull.Value : Cut(raw, 1100));
        using var bulk = new SqlBulkCopy(cn) { DestinationTableName = "dm.ImportIssue" };
        foreach (System.Data.DataColumn c in dt.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(dt).ConfigureAwait(false);
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>stg などツールが作ったテーブルの一覧（行数つき）。</summary>
    public async Task<List<TableInfo>> ListTablesAsync(CancellationToken ct = default)
    {
        return await db.QueryAsync("""
            SELECT s.name AS SchemaName, t.name AS TableName,
                   (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0,1)) AS RowCnt,
                   (SELECT COUNT(*) FROM sys.columns c WHERE c.object_id = t.object_id) AS ColCnt,
                   t.create_date
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name NOT IN (N'dm')
            ORDER BY s.name, t.name
            """,
            r => new TableInfo(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2)), r.GetInt32(3), r.GetDateTime(4)),
            null, ct).ConfigureAwait(false);
    }

    public Task DropTableAsync(string table, CancellationToken ct = default)
    {
        var (s, _) = ColumnNames.SplitTable(table);
        if (s.Equals("dm", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("管理用テーブルは削除できません。");
        return db.ExecuteAsync($"DROP TABLE {ColumnNames.QuoteTable(table)}", null, ct);
    }
}

public sealed record TableInfo(string Schema, string Name, long Rows, int Columns, DateTime CreatedAt)
{
    public string FullName => $"{Schema}.{Name}";
    public override string ToString() => $"{FullName}（{Rows:N0}行）";
}
