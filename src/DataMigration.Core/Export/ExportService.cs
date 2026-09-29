using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataMigration.Core.Data;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;
using Microsoft.Data.SqlClient;

namespace DataMigration.Core.Export;

public sealed record ExportProgress(long SourceRows, long TotalRows, long OutputRows, long ErrorRows, TimeSpan Elapsed)
{
    public double Fraction => TotalRows > 0 ? Math.Min(1.0, (double)SourceRows / TotalRows) : 0;
}

public sealed class OutputFileInfo
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public long Rows { get; set; }
    public string Kind { get; set; } = "データ";
}

public sealed class ExportResult
{
    public long JobId { get; set; }
    public string Status { get; set; } = "";
    public long SourceRows { get; set; }
    public long OutputRows { get; set; }
    public long FilteredRows { get; set; }
    public long DuplicateRows { get; set; }
    public long ErrorRows { get; set; }
    public List<OutputFileInfo> Files { get; set; } = [];
    public string? ErrorFile { get; set; }
    public string OutputTarget { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
    public string? Message { get; set; }

    /// <summary>件数照合: 元の件数 = 出力 + 抽出条件で除外 + 重複除外 + エラー除外。</summary>
    public bool Reconciled(ErrorRowAction action) =>
        action == ErrorRowAction.OutputBlank
            ? SourceRows == OutputRows + FilteredRows + DuplicateRows
            : SourceRows == OutputRows + FilteredRows + DuplicateRows + ErrorRows;
}

public sealed class ExportRequest
{
    public required MappingDefinition Definition { get; init; }
    public int? MappingVersion { get; init; }
    public long? MappingVersionId { get; init; }
    /// <summary>出力先フォルダー（ファイル出力・Power Platform）。</summary>
    public string OutputFolder { get; init; } = "";
    public int MaxErrorsToKeep { get; init; } = 10000;
}

/// <summary>
/// ④ 変換定義に従って出力する。取込テーブルを逐次読み → 変換 → 書き出し。
/// 件数照合（元＝出力＋除外＋エラー）と出力ファイルのハッシュを履歴に残す。
/// </summary>
public sealed class ExportService(SqlDb db)
{
    public async Task<ExportResult> RunAsync(ExportRequest req, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var def = req.Definition;
        var sw = Stopwatch.StartNew();
        var result = new ExportResult();
        var errors = new List<(long Row, string? Field, string Reason, string? Value)>();
        long jobId = await InsertJobAsync(req, ct).ConfigureAwait(false);
        result.JobId = jobId;
        string? errPath = null;
        StreamWriter? errWriter = null;

        try
        {
            if (def.Fields.Count == 0) throw new InvalidOperationException("出力項目がありません。");
            bool fileOutput = def.Output.Format != OutputFormat.SqlTable;
            string folder = req.OutputFolder;
            if (fileOutput)
            {
                if (string.IsNullOrWhiteSpace(folder)) throw new InvalidOperationException("出力先フォルダーを指定してください。");
                if (def.Output.Format is OutputFormat.SharePointList or OutputFormat.Dataverse)
                    folder = Path.Combine(folder, ExpandName("{name}_{yyyyMMdd}_{HHmmss}", def, 0));
                Directory.CreateDirectory(folder);
                errPath = Path.Combine(folder, ExpandName(def.Output.FileNameTemplate, def, 0).TrimEnd('.') + "_エラー.csv");
            }

            await using var cn = await db.OpenAsync(ct).ConfigureAwait(false);
            var (cols, total, hasRowNo) = await SourceInfoAsync(cn, def, ct).ConfigureAwait(false);
            var converter = new RowConverter(def, cols);
            var stats = FieldStats.Create(def);
            await using var cmd = SqlDb.Command(cn, BuildSelect(def, cols, null, hasRowNo), null);
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);

            var seen = def.DistinctBy.Count > 0 ? new HashSet<string>(StringComparer.Ordinal) : null;
            var distinctIdx = def.DistinctBy.Select(n => def.Fields.FindIndex(f => f.Name == n)).Where(i => i >= 0).ToArray();

            // 出力先の準備
            IRowWriter? writer = null;
            OutputFileInfo? current = null;
            FileStream? currentStream = null;
            int part = 0;
            SqlTableSink? sink = null;
            if (!fileOutput)
            {
                sink = new SqlTableSink(def, string.IsNullOrWhiteSpace(def.Output.TargetConnectionString) ? db.ConnectionString : def.Output.TargetConnectionString);
                await sink.PrepareAsync(ct).ConfigureAwait(false);
                result.OutputTarget = sink.TargetDescription;
            }
            else result.OutputTarget = folder;

            void OpenPart()
            {
                part++;
                var name = ExpandName(def.Output.FileNameTemplate, def, def.Output.SplitRows > 0 ? part : 0);
                if (!Path.HasExtension(name)) name += TransformCatalog.DefaultExtension(def.Output.Format);
                var path = Path.Combine(folder, name);
                currentStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
                writer = RowWriterFactory.Create(currentStream, def);
                writer.Begin();
                current = new OutputFileInfo { Path = path };
                result.Files.Add(current);
            }
            void ClosePart()
            {
                if (writer == null) return;
                writer.End();
                writer.Dispose();
                writer = null;
                current!.Size = new FileInfo(current.Path).Length;
            }

            long srcRow = 0;
            var values = new string?[cols.Count];
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                srcRow++;
                for (int i = 0; i < cols.Count; i++) values[i] = reader.IsDBNull(i) ? null : reader.GetString(i);

                if (!converter.Accept(values)) { result.FilteredRows++; ReportMaybe(); continue; }
                var row = converter.Convert(values, result.OutputRows + 1);

                if (row.HasError)
                {
                    result.ErrorRows++;
                    if (errPath != null && errWriter == null) errWriter = OpenErrorFile(errPath, cols);
                    foreach (var e in row.Errors)
                    {
                        if (errors.Count < req.MaxErrorsToKeep) errors.Add((srcRow, e.Field, e.Reason, e.Value));
                        errWriter?.WriteLine(Csv(srcRow.ToString(CultureInfo.InvariantCulture), e.Field, e.Reason, e.Value) + "," + string.Join(",", values.Select(v => Q(v))));
                    }
                    if (def.Output.ErrorRows == ErrorRowAction.Abort)
                        throw new InvalidOperationException($"{srcRow} 行目でエラーのため中止しました: {row.Errors[0].Field} {row.Errors[0].Reason}");
                    if (def.Output.ErrorRows == ErrorRowAction.Skip) { ReportMaybe(); continue; }
                }

                if (seen != null)
                {
                    var key = string.Join("\u001F", distinctIdx.Select(i => row.Text[i] ?? ""));
                    if (!seen.Add(key)) { result.DuplicateRows++; ReportMaybe(); continue; }
                }

                for (int i = 0; i < stats.Length; i++) stats[i].Add(row.Text[i], row.Typed[i]);
                if (sink != null) await sink.AddAsync(row, ct).ConfigureAwait(false);
                else
                {
                    if (writer == null || (def.Output.SplitRows > 0 && current!.Rows >= def.Output.SplitRows))
                    {
                        ClosePart();
                        OpenPart();
                    }
                    writer!.Write(row);
                    current!.Rows++;
                }
                result.OutputRows++;
                ReportMaybe();
            }

            void ReportMaybe()
            {
                if ((srcRow & 0x1FFF) == 0) progress?.Report(new ExportProgress(srcRow, total, result.OutputRows, result.ErrorRows, sw.Elapsed));
            }

            result.SourceRows = srcRow;
            if (sink != null)
            {
                await sink.CompleteAsync(ct).ConfigureAwait(false);
                sink.Dispose();
            }
            else
            {
                if (writer == null) OpenPart(); // 0件でもヘッダーだけのファイルを作る
                ClosePart();
            }
            errWriter?.Dispose();
            errWriter = null;
            if (errPath != null && File.Exists(errPath)) result.ErrorFile = errPath;

            foreach (var f in result.Files) f.Sha256 = await HashFileAsync(f.Path, ct).ConfigureAwait(false);

            // Power Platform 向けのスクリプト一式
            if (def.Output.Format is OutputFormat.SharePointList or OutputFormat.Dataverse)
            {
                var dataverse = def.Output.Format == OutputFormat.Dataverse;
                var plan = PowerPlatformPlan.Build(def, stats, dataverse);
                var csvName = Path.GetFileName(result.Files[0].Path);
                if (result.Files.Count > 1) result.Message = "Power Platform 向けの出力ではファイル分割を使わず1ファイルにしてください（スクリプトは先頭ファイルだけを読みます）。";
                var gen = dataverse
                    ? PowerPlatformScripts.Dataverse(def, plan, csvName, result.OutputRows)
                    : PowerPlatformScripts.SharePoint(def, plan, csvName, result.OutputRows);
                foreach (var g in gen)
                {
                    var p = Path.Combine(folder, g.FileName);
                    File.WriteAllText(p, g.Content, new UTF8Encoding(true));
                    result.Files.Add(new OutputFileInfo { Path = p, Size = new FileInfo(p).Length, Sha256 = await HashFileAsync(p, ct).ConfigureAwait(false), Kind = g.Description });
                }
            }

            result.Status = result.ErrorRows > 0 ? ImportService.Status.Warning : ImportService.Status.Success;
            if (!result.Reconciled(def.Output.ErrorRows))
            {
                result.Status = ImportService.Status.Warning;
                result.Message = (result.Message + " 件数照合が一致しません。").Trim();
            }
            progress?.Report(new ExportProgress(srcRow, Math.Max(total, srcRow), result.OutputRows, result.ErrorRows, sw.Elapsed));
        }
        catch (OperationCanceledException)
        {
            result.Status = ImportService.Status.Canceled;
            result.Message = "利用者が中止しました。途中までの出力ファイルは不完全です。";
        }
        catch (Exception ex)
        {
            result.Status = ImportService.Status.Failed;
            result.Message = ex.Message;
        }
        finally
        {
            errWriter?.Dispose();
            result.Elapsed = sw.Elapsed;
            await FinishJobAsync(result, errors).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>変換結果のプレビュー（先頭 N 件）。ファイルも履歴も作らない。</summary>
    public async Task<PreviewResult> PreviewAsync(MappingDefinition def, int maxRows = 200, CancellationToken ct = default)
    {
        await using var cn = await db.OpenAsync(ct).ConfigureAwait(false);
        var (cols, total, hasRowNo) = await SourceInfoAsync(cn, def, ct).ConfigureAwait(false);
        var converter = new RowConverter(def, cols);
        // 抽出条件で除外される分を見込んで多めに読む
        await using var cmd = SqlDb.Command(cn, BuildSelect(def, cols, maxRows * 20, hasRowNo), null);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var pr = new PreviewResult { TotalSourceRows = total };
        var values = new string?[cols.Count];
        long n = 0;
        while (pr.Rows.Count < maxRows && await r.ReadAsync(ct).ConfigureAwait(false))
        {
            n++;
            for (int i = 0; i < cols.Count; i++) values[i] = r.IsDBNull(i) ? null : r.GetString(i);
            if (!converter.Accept(values)) { pr.Filtered++; continue; }
            var row = converter.Convert(values, pr.Rows.Count + 1);
            pr.Rows.Add((n, row, (string?[])values.Clone()));
        }
        pr.SourceColumns = cols;
        pr.ScannedRows = n;
        return pr;
    }

    /// <summary>データを出さずに Power Platform のスクリプトだけを作る（列定義の事前レビュー用）。</summary>
    public static List<OutputFileInfo> GenerateScriptsOnly(MappingDefinition def, string folder)
    {
        var dataverse = def.Output.Format == OutputFormat.Dataverse;
        if (!dataverse && def.Output.Format != OutputFormat.SharePointList) throw new InvalidOperationException("出力形式が SharePoint リストまたは Dataverse のときに使えます。");
        Directory.CreateDirectory(folder);
        var plan = PowerPlatformPlan.Build(def, FieldStats.FromDefinition(def), dataverse);
        var csvName = ExpandName(def.Output.FileNameTemplate, def, 0) + ".csv";
        var gen = dataverse ? PowerPlatformScripts.Dataverse(def, plan, csvName, 0) : PowerPlatformScripts.SharePoint(def, plan, csvName, 0);
        var list = new List<OutputFileInfo>();
        foreach (var g in gen)
        {
            var p = Path.Combine(folder, g.FileName);
            File.WriteAllText(p, g.Content, new UTF8Encoding(true));
            list.Add(new OutputFileInfo { Path = p, Size = new FileInfo(p).Length, Kind = g.Description });
        }
        return list;
    }

    private static async Task<(List<string> Cols, long Total, bool HasRowNo)> SourceInfoAsync(SqlConnection cn, MappingDefinition def, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(def.SourceTable)) throw new InvalidOperationException("元データ（取込テーブル）を選んでください。");
        var (s, t) = ColumnNames.SplitTable(def.SourceTable);
        var all = await ImportService.GetColumnsAsync(cn, s, t, ct).ConfigureAwait(false);
        if (all.Count == 0) throw new InvalidOperationException($"元データのテーブル {s}.{t} がありません。");
        var cols = all.Where(c => !ColumnNames.IsSystemColumn(c)).ToList();
        await using var cmd = SqlDb.Command(cn, $"SELECT COUNT_BIG(*) FROM {ColumnNames.QuoteTable(def.SourceTable)}", null);
        long total = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        return (cols, total, all.Contains(ColumnNames.RowNo, StringComparer.OrdinalIgnoreCase));
    }

    internal static string BuildSelect(MappingDefinition def, IReadOnlyList<string> cols, int? top = null, bool hasRowNo = true)
    {
        var select = string.Join(", ", cols.Select(c => $"CONVERT(NVARCHAR(MAX), {ColumnNames.Quote(c)}, 121) AS {ColumnNames.Quote(c)}"));
        var orders = new List<string>();
        foreach (var o in def.OrderBy.Where(o => !string.IsNullOrWhiteSpace(o)))
        {
            bool desc = o.StartsWith('-');
            var name = desc ? o[1..] : o;
            if (!cols.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            orders.Add($"{ColumnNames.Quote(name)}{(desc ? " DESC" : "")}");
        }
        var sb = new StringBuilder("SELECT ");
        if (top.HasValue) sb.Append($"TOP ({top.Value}) ");
        sb.Append(select).Append(" FROM ").Append(ColumnNames.QuoteTable(def.SourceTable));
        if (hasRowNo) orders.Add(ColumnNames.Quote(ColumnNames.RowNo));
        if (orders.Count > 0) sb.Append(" ORDER BY ").Append(string.Join(", ", orders));
        return sb.ToString();
    }

    public static string ExpandName(string template, MappingDefinition def, int seq)
    {
        var now = DateTime.Now;
        var s = (string.IsNullOrWhiteSpace(template) ? "{name}" : template)
            .Replace("{name}", def.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("{yyyyMMdd}", now.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
            .Replace("{HHmmss}", now.ToString("HHmmss", CultureInfo.InvariantCulture))
            .Replace("{seq}", seq.ToString("000", CultureInfo.InvariantCulture));
        if (seq > 0 && !template.Contains("{seq}", StringComparison.Ordinal))
        {
            var ext = Path.GetExtension(s);
            s = (ext.Length > 0 ? s[..^ext.Length] : s) + $"_{seq:000}" + ext;
        }
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    private static StreamWriter OpenErrorFile(string path, IReadOnlyList<string> cols)
    {
        var w = new StreamWriter(path, false, new UTF8Encoding(true));
        w.WriteLine(Csv("元の行番号", "項目", "理由", "値") + "," + string.Join(",", cols.Select(c => Q(c))));
        return w;
    }

    private static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
    private static string Csv(params string?[] v) => string.Join(",", v.Select(Q));

    internal static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var h = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(h);
    }

    private async Task<long> InsertJobAsync(ExportRequest req, CancellationToken ct)
    {
        var d = req.Definition;
        return await db.ScalarAsync<long>("""
            INSERT dm.ExportJob (StartedAt, Status, MappingVersionId, MappingName, MappingVersion, SourceTable, OutputFormat, DefinitionJson, UserName, MachineName)
            OUTPUT INSERTED.Id
            VALUES (SYSDATETIME(), @status, @vid, @name, @ver, @src, @fmt, @json, @user, @machine)
            """,
            new
            {
                status = ImportService.Status.Running,
                vid = req.MappingVersionId,
                name = d.Name,
                ver = req.MappingVersion,
                src = d.SourceTable,
                fmt = TransformCatalog.FormatLabel(d.Output.Format),
                json = JsonSerializer.Serialize(d, JsonDefaults.Compact),
                user = Environment.UserName,
                machine = Environment.MachineName,
            }, ct).ConfigureAwait(false);
    }

    private async Task FinishJobAsync(ExportResult r, List<(long Row, string? Field, string Reason, string? Value)> errors)
    {
        await using var cn = await db.OpenAsync().ConfigureAwait(false);
        var files = r.Files.Select(f => new { f.Path, f.Size, f.Sha256, f.Rows, f.Kind }).ToList();
        await using (var cmd = SqlDb.Command(cn, """
            UPDATE dm.ExportJob SET FinishedAt = SYSDATETIME(), Status = @status, OutputTarget = @target, OutputFilesJson = @files,
                SourceRows = @src, OutputRows = @out, FilteredRows = @filtered, ErrorRows = @err, ElapsedMs = @ms, Message = @msg
            WHERE Id = @id
            """, new
            {
                status = r.Status,
                target = r.OutputTarget,
                files = JsonSerializer.Serialize(files, JsonDefaults.Compact),
                src = r.SourceRows,
                @out = r.OutputRows,
                filtered = r.FilteredRows + r.DuplicateRows,
                err = r.ErrorRows,
                ms = (long)r.Elapsed.TotalMilliseconds,
                msg = r.Message,
                id = r.JobId,
            }))
        {
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        if (errors.Count == 0) return;
        var dt = new DataTable();
        dt.Columns.Add("JobId", typeof(long));
        dt.Columns.Add("RowNo", typeof(long));
        dt.Columns.Add("Field", typeof(string));
        dt.Columns.Add("Reason", typeof(string));
        dt.Columns.Add("Value", typeof(string));
        foreach (var (row, field, reason, value) in errors)
            dt.Rows.Add(r.JobId, row, (object?)Cut(field, 200) ?? DBNull.Value, Cut(reason, 400), (object?)Cut(value, 1100) ?? DBNull.Value);
        using var bulk = new SqlBulkCopy(cn) { DestinationTableName = "dm.ExportError" };
        foreach (DataColumn c in dt.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(dt).ConfigureAwait(false);
    }

    private static string? Cut(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];
}

public sealed class PreviewResult
{
    public List<(long SourceRow, ConvertedRow Row, string?[] Source)> Rows { get; } = [];
    public IReadOnlyList<string> SourceColumns { get; set; } = [];
    public long TotalSourceRows { get; set; }
    public long ScannedRows { get; set; }
    public long Filtered { get; set; }
}
