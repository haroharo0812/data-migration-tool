using System.Globalization;
using System.Text;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;

namespace DataMigration.Core.Export;

/// <summary>出力項目の定義から SQL Server の型・リテラルを作る。</summary>
public static class SqlTypes
{
    public static string SqlType(OutputField f) => f.Type switch
    {
        FieldType.Integer => "BIGINT",
        FieldType.Decimal => $"DECIMAL(38,{Math.Clamp(f.Scale, 0, 18)})",
        FieldType.Date => "DATE",
        FieldType.DateTime => "DATETIME2(0)",
        FieldType.Boolean => "BIT",
        _ => f.Length is > 0 and <= 4000 ? $"NVARCHAR({f.Length})" : "NVARCHAR(MAX)",
    };

    public static Type ClrType(OutputField f) => f.Type switch
    {
        FieldType.Integer => typeof(long),
        FieldType.Decimal => typeof(decimal),
        FieldType.Date or FieldType.DateTime => typeof(DateTime),
        FieldType.Boolean => typeof(bool),
        _ => typeof(string),
    };

    public static string CreateTableSql(string quotedTable, IReadOnlyList<OutputField> fields, string nl = "\r\n")
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ").Append(quotedTable).Append(" (").Append(nl);
        for (int i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            sb.Append("    ").Append(ColumnNames.Quote(f.Name)).Append(' ').Append(SqlType(f)).Append(f.Required ? " NOT NULL" : " NULL");
            sb.Append(i < fields.Count - 1 ? "," : "").Append(nl);
        }
        sb.Append(");").Append(nl);
        return sb.ToString();
    }

    /// <summary>INSERT 文に埋め込む値。日付・数値は型付きの値から作るので書式の影響を受けない。</summary>
    public static string Literal(OutputField f, string? text, object? typed)
    {
        if (text == null) return "NULL";
        return typed switch
        {
            long l => l.ToString(CultureInfo.InvariantCulture),
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "1" : "0",
            DateTime dt when f.Type == FieldType.Date => $"'{dt:yyyy-MM-dd}'",
            DateTime dt => $"'{dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)}'",
            _ => "N'" + text.Replace("'", "''") + "'",
        };
    }
}
