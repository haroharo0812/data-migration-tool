namespace DataMigration.Core.Text;

/// <summary>SQL Server の列名・表名として安全な名前を作る。</summary>
public static class ColumnNames
{
    /// <summary>取込時にツールが付ける管理列（元ファイルの行番号など）。</summary>
    public const string RowNo = "_RowNo";
    public const string SourceLine = "_SrcLine";

    public static bool IsSystemColumn(string name) =>
        name.Equals(RowNo, StringComparison.OrdinalIgnoreCase) || name.Equals(SourceLine, StringComparison.OrdinalIgnoreCase);

    /// <summary>ヘッダーの値を列名にする。空は「列n」、重複は「名前_2」、管理列と同名は「名前_src」。</summary>
    public static List<string> MakeUnique(IEnumerable<string?> raw)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RowNo, SourceLine };
        var result = new List<string>();
        int i = 0;
        foreach (var r in raw)
        {
            i++;
            var name = (r ?? "").Trim().Replace("\r", "").Replace("\n", "").Replace("﻿", "");
            if (name.Length == 0) name = $"列{i}";
            if (name.Length > 120) name = name[..120];
            if (IsSystemColumn(name)) name += "_src";
            var candidate = name;
            int n = 2;
            while (!used.Add(candidate)) candidate = $"{name}_{n++}";
            result.Add(candidate);
        }
        return result;
    }

    /// <summary>[ ] で囲んだ識別子。] は ]] にエスケープする。</summary>
    public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    /// <summary>schema.table 形式を [schema].[table] にする。スキーマ省略時は既定値。</summary>
    public static string QuoteTable(string name, string defaultSchema = "stg")
    {
        var (schema, table) = SplitTable(name, defaultSchema);
        return Quote(schema) + "." + Quote(table);
    }

    public static (string Schema, string Table) SplitTable(string name, string defaultSchema = "stg")
    {
        name = name.Trim();
        // [a].[b] / a.b / b を受け付ける
        var parts = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inBracket = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (inBracket)
            {
                if (c == ']')
                {
                    if (i + 1 < name.Length && name[i + 1] == ']') { cur.Append(']'); i++; }
                    else inBracket = false;
                }
                else cur.Append(c);
            }
            else if (c == '[') inBracket = true;
            else if (c == '.') { parts.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        parts.Add(cur.ToString());
        if (parts.Count >= 2) return (parts[^2].Trim(), parts[^1].Trim());
        return (defaultSchema, parts[0].Trim());
    }

    /// <summary>ファイル名から取込先テーブル名の候補を作る。</summary>
    public static string TableNameFromFile(string path)
    {
        var baseName = Path.GetFileNameWithoutExtension(path);
        var chars = baseName.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        if (s.Length == 0) s = "import";
        if (s.Length > 100) s = s[..100];
        return s;
    }
}
