using System.Text;
using DataMigration.Core.Analysis;

namespace DataMigration.Core.Mapping;

/// <summary>構造解析の結果から変換定義のひな形を作る。</summary>
public static class MappingFactory
{
    public static MappingDefinition FromProfile(TableProfile p, string? name = null)
    {
        var def = new MappingDefinition
        {
            Name = name ?? $"{p.Source}_移行",
            SourceTable = p.Source,
            Description = $"{p.Source} の解析結果（{p.AnalyzedAt:yyyy/MM/dd HH:mm}・{p.RowCount:N0}行）から作成",
        };
        foreach (var c in p.Columns) def.Fields.Add(FieldFromColumn(c, def));
        def.Output.TargetTable = Text.ColumnNames.SplitTable(p.Source).Table;
        AssignApiNames(def.Fields);
        return def;
    }

    public static OutputField FieldFromColumn(ColumnProfile c, MappingDefinition def)
    {
        var f = new OutputField { Name = c.Name, Source = c.Name, SourceKind = SourceKind.Column };
        if (c.WhitespaceEdgeCount > 0) f.Transforms.Add(new TransformStep { Kind = TransformKind.Trim });
        if (c.HalfWidthKanaCount > 0) f.Transforms.Add(new TransformStep { Kind = TransformKind.HalfKanaToFull });
        switch (c.Kind)
        {
            case InferredKind.Integer:
                f.Type = FieldType.Integer;
                break;
            case InferredKind.Decimal:
                f.Type = FieldType.Decimal;
                f.Scale = c.DecimalScale;
                break;
            case InferredKind.Date:
                f.Type = FieldType.Date;
                f.InputFormat = c.DateFormat ?? "";
                f.Format = "yyyy-MM-dd";
                break;
            case InferredKind.DateTime:
                f.Type = FieldType.DateTime;
                f.InputFormat = c.DateFormat ?? "";
                f.Format = "yyyy-MM-dd HH:mm:ss";
                break;
            case InferredKind.Boolean:
                f.Type = FieldType.Boolean;
                f.Format = "1|0";
                break;
            default:
                f.Type = FieldType.Text;
                f.Length = c.MaxLength;
                break;
        }
        f.Required = c.IsKeyCandidate;
        return f;
    }

    /// <summary>コード値候補の列から変換表のひな形を作る（旧値→旧値。To を利用者が書き換える）。</summary>
    public static CodeMapTable CodeMapFromColumn(ColumnProfile c) => new()
    {
        Name = c.Name,
        Unmatched = "Error",
        Entries = c.TopValues.OrderBy(v => v.Value, StringComparer.Ordinal).Select(v => new CodeMapEntry { From = v.Value, To = v.Value }).ToList(),
    };

    /// <summary>
    /// 空の ApiName を英数字で埋める。英数字だけの項目名はそのまま（小文字化）、
    /// 日本語の項目名は「field01」のように連番にする（SharePoint は日本語の内部名を _x30a2_ 形式に変換してしまうため）。
    /// </summary>
    public static void AssignApiNames(IList<OutputField> fields)
    {
        var used = new HashSet<string>(fields.Where(f => !string.IsNullOrWhiteSpace(f.ApiName)).Select(f => f.ApiName), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < fields.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(fields[i].ApiName)) continue;
            var candidate = ToAscii(fields[i].Name);
            if (candidate.Length == 0 || Reserved.Contains(candidate)) candidate = $"field{i + 1:00}";
            var unique = candidate;
            int n = 2;
            while (!used.Add(unique)) unique = $"{candidate}{n++}";
            fields[i].ApiName = unique;
        }
    }

    // SharePoint・Dataverse で既に使われている名前
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "title", "created", "modified", "author", "editor", "name", "owner", "ownerid", "statecode", "statuscode",
        "createdon", "modifiedon", "createdby", "modifiedby", "versionnumber", "attachments", "contenttype",
    };

    internal static string ToAscii(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if ((c == '_' || c == ' ' || c == '-') && sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var r = sb.ToString().Trim('_');
        // 日本語が混ざっていた名前（例: 顧客CD → cd）は意味が落ちるので採用しない
        if (s.Any(c => c > 0x7F)) return "";
        if (r.Length > 0 && char.IsAsciiDigit(r[0])) r = "f" + r;
        return r.Length > 40 ? r[..40] : r;
    }
}
