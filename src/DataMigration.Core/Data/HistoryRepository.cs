using System.Data;
using System.Text;

namespace DataMigration.Core.Data;

public sealed record HistoryEntry(string Kind, long Id, DateTime At, string Status, string Target, string? Detail, long? Rows, long? Problems, long? ElapsedMs, string UserName);

public sealed class HistoryFilter
{
    public string? Kind { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? Keyword { get; set; }
    public int Max { get; set; } = 1000;
}

/// <summary>⑤ 履歴（取込・解析・定義保存・出力）の検索と詳細。</summary>
public sealed class HistoryRepository(SqlDb db)
{
    public Task<List<HistoryEntry>> SearchAsync(HistoryFilter f, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT TOP (@max) Kind, Id, At, Status, Target, Detail, RowTotal, Problems, ElapsedMs, UserName
            FROM dm.vHistory
            WHERE (@kind IS NULL OR Kind = @kind)
              AND (@from IS NULL OR At >= @from)
              AND (@to IS NULL OR At < DATEADD(DAY, 1, @to))
              AND (@kw IS NULL OR Target LIKE @kw OR Detail LIKE @kw OR Status LIKE @kw)
            ORDER BY At DESC, Id DESC
            """,
            r => new HistoryEntry(r.GetString(0), r.GetInt64(1), r.GetDateTime(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                r.IsDBNull(8) ? null : r.GetInt64(8), r.GetString(9)),
            new
            {
                max = f.Max,
                kind = string.IsNullOrEmpty(f.Kind) ? null : f.Kind,
                from = f.From?.Date,
                to = f.To?.Date,
                kw = string.IsNullOrWhiteSpace(f.Keyword) ? null : "%" + f.Keyword.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%",
            }, ct);

    /// <summary>履歴1件の詳細（項目名→値）と、問題・エラーの一覧。</summary>
    public async Task<(List<KeyValuePair<string, string>> Fields, DataTable? Problems)> DetailAsync(string kind, long id, CancellationToken ct = default)
    {
        string sql;
        string? problemsSql = null;
        switch (kind)
        {
            case "取込":
                sql = """
                    SELECT Id AS [ジョブID], Status AS [状態], StartedAt AS [開始], FinishedAt AS [終了], SourcePath AS [元ファイル], FileSize AS [サイズ(バイト)],
                           FileSha256 AS [SHA-256], EncodingName AS [文字コード], TargetTable AS [取込先], LoadMode AS [方式], ColumnCount AS [列数],
                           TotalRows AS [行数], IssueCount AS [問題件数], ElapsedMs AS [所要(ms)], Message AS [メッセージ], UserName AS [実行者], MachineName AS [端末],
                           OptionsJson AS [読込設定]
                    FROM dm.ImportJob WHERE Id = @id
                    """;
                problemsSql = "SELECT TOP (5000) LineNumber AS [行], Reason AS [内容], RawText AS [元の行] FROM dm.ImportIssue WHERE JobId = @id ORDER BY LineNumber";
                break;
            case "解析":
                sql = "SELECT Id AS [解析ID], RunAt AS [実行], TableName AS [対象], TotalRows AS [行数], ColumnCount AS [列数], SampleLimit AS [先頭N件], ElapsedMs AS [所要(ms)], UserName AS [実行者] FROM dm.AnalysisRun WHERE Id = @id";
                break;
            case "定義保存":
                sql = "SELECT v.Id AS [版ID], d.Name AS [定義名], v.Version AS [版], v.SavedAt AS [保存], v.SavedBy AS [保存者], v.Comment AS [コメント], v.Json AS [定義] FROM dm.MappingVersion v JOIN dm.MappingDefinition d ON d.Id = v.DefinitionId WHERE v.Id = @id";
                break;
            case "出力":
                sql = """
                    SELECT Id AS [ジョブID], Status AS [状態], StartedAt AS [開始], FinishedAt AS [終了], MappingName AS [変換定義], MappingVersion AS [版],
                           SourceTable AS [元データ], OutputFormat AS [形式], OutputTarget AS [出力先], SourceRows AS [元の件数], OutputRows AS [出力件数],
                           FilteredRows AS [除外件数], ErrorRows AS [エラー件数], ElapsedMs AS [所要(ms)], Message AS [メッセージ], UserName AS [実行者],
                           MachineName AS [端末], OutputFilesJson AS [出力ファイル]
                    FROM dm.ExportJob WHERE Id = @id
                    """;
                problemsSql = "SELECT TOP (5000) RowNo AS [元の行], Field AS [項目], Reason AS [理由], Value AS [値] FROM dm.ExportError WHERE JobId = @id ORDER BY RowNo";
                break;
            default:
                throw new ArgumentException(kind);
        }
        var dt = await db.QueryTableAsync(sql, new { id }, ct).ConfigureAwait(false);
        var fields = new List<KeyValuePair<string, string>>();
        if (dt.Rows.Count > 0)
        {
            foreach (DataColumn c in dt.Columns)
            {
                var v = dt.Rows[0][c];
                var s = v is DBNull ? "" : v is DateTime d ? d.ToString("yyyy/MM/dd HH:mm:ss.fff") : Convert.ToString(v, System.Globalization.CultureInfo.CurrentCulture) ?? "";
                fields.Add(new(c.ColumnName, s));
            }
        }
        DataTable? problems = null;
        if (problemsSql != null) problems = await db.QueryTableAsync(problemsSql, new { id }, ct).ConfigureAwait(false);
        return (fields, problems);
    }

    public Task<string?> ExportDefinitionJsonAsync(long exportJobId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("SELECT DefinitionJson FROM dm.ExportJob WHERE Id = @id", new { id = exportJobId }, ct);

    public Task<string?> ImportOptionsJsonAsync(long importJobId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("SELECT OptionsJson FROM dm.ImportJob WHERE Id = @id", new { id = importJobId }, ct);

    public async Task<(string Path, string Table, string Mode)?> ImportJobAsync(long id, CancellationToken ct = default)
    {
        var rows = await db.QueryAsync("SELECT SourcePath, TargetTable, LoadMode FROM dm.ImportJob WHERE Id = @id",
            r => (r.GetString(0), r.GetString(1), r.GetString(2)), new { id }, ct).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>指定日より古い取込・解析・出力の履歴を削除する（定義の版は残す）。削除件数を返す。</summary>
    public async Task<int> PurgeAsync(DateTime before, CancellationToken ct = default)
    {
        return await db.ScalarAsync<int>("""
            DECLARE @n INT = 0;
            DELETE FROM dm.ImportJob WHERE StartedAt < @before; SET @n += @@ROWCOUNT;
            DELETE FROM dm.AnalysisRun WHERE RunAt < @before; SET @n += @@ROWCOUNT;
            DELETE FROM dm.ExportJob WHERE StartedAt < @before; SET @n += @@ROWCOUNT;
            SELECT @n;
            """, new { before }, ct).ConfigureAwait(false);
    }

    /// <summary>一覧を CSV にする（監査用）。</summary>
    public static void ExportCsv(IEnumerable<HistoryEntry> rows, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        static string Q(object? v) => "\"" + (Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "").Replace("\"", "\"\"") + "\"";
        w.WriteLine("\"種別\",\"ID\",\"日時\",\"状態\",\"対象\",\"内容\",\"件数\",\"問題件数\",\"所要(ms)\",\"実行者\"");
        foreach (var r in rows)
            w.WriteLine(string.Join(",", Q(r.Kind), Q(r.Id), Q(r.At.ToString("yyyy/MM/dd HH:mm:ss")), Q(r.Status), Q(r.Target), Q(r.Detail), Q(r.Rows), Q(r.Problems), Q(r.ElapsedMs), Q(r.UserName)));
    }
}
