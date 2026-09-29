using System.Data;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;
using Microsoft.Data.SqlClient;

namespace DataMigration.Core.Export;

/// <summary>SQL Server のテーブルへ直接出力する（型付きの列で作り、SqlBulkCopy で1万件ずつ入れる）。</summary>
internal sealed class SqlTableSink(MappingDefinition def, string connectionString) : IDisposable
{
    private const int Chunk = 10000;
    private readonly DataTable _buffer = new();
    private SqlConnection? _cn;
    private string _table = "";

    public string TargetDescription { get; private set; } = "";

    public async Task PrepareAsync(CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(def.Output.TargetTable) ? def.Name : def.Output.TargetTable;
        _table = ColumnNames.QuoteTable(name, "out");
        var (schema, _) = ColumnNames.SplitTable(name, "out");
        _cn = new SqlConnection(connectionString);
        await _cn.OpenAsync(ct).ConfigureAwait(false);
        TargetDescription = $"{_cn.DataSource}/{_cn.Database} {_table}";

        await Exec($"IF SCHEMA_ID(N'{schema.Replace("'", "''")}') IS NULL EXEC(N'CREATE SCHEMA {ColumnNames.Quote(schema).Replace("'", "''")}')", ct).ConfigureAwait(false);
        var esc = _table.Replace("'", "''");
        await Exec($"IF OBJECT_ID(N'{esc}') IS NULL {SqlTypes.CreateTableSql(_table, def.Fields, "\n")}", ct).ConfigureAwait(false);
        if (def.Output.TruncateTarget) await Exec($"TRUNCATE TABLE {_table}", ct).ConfigureAwait(false);

        foreach (var f in def.Fields) _buffer.Columns.Add(f.Name, SqlTypes.ClrType(f));
    }

    private async Task Exec(string sql, CancellationToken ct)
    {
        await using var cmd = _cn!.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task AddAsync(ConvertedRow row, CancellationToken ct)
    {
        var values = new object[row.Typed.Length];
        for (int i = 0; i < values.Length; i++)
        {
            // 文字列の項目は整形後の文字列、それ以外は型付きの値（書式の影響を受けない）を入れる
            values[i] = row.Text[i] == null ? DBNull.Value
                : def.Fields[i].Type == FieldType.Text ? row.Text[i]!
                : row.Typed[i] ?? DBNull.Value;
        }
        _buffer.Rows.Add(values);
        if (_buffer.Rows.Count >= Chunk) await FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        if (_buffer.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(_cn!, SqlBulkCopyOptions.TableLock, null) { DestinationTableName = _table, BulkCopyTimeout = 0 };
        foreach (DataColumn c in _buffer.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(_buffer, ct).ConfigureAwait(false);
        _buffer.Clear();
    }

    public Task CompleteAsync(CancellationToken ct) => FlushAsync(ct);

    public void Dispose()
    {
        _cn?.Dispose();
        _buffer.Dispose();
    }
}
