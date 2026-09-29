using System.Globalization;
using DataMigration.Core.Mapping;

namespace DataMigration.Core.Export;

/// <summary>
/// 出力した値の実績（最大長・選択肢の候補・数値の範囲）。
/// SharePoint/Dataverse の列定義を実データに合わせて作るために、出力中に集める。
/// </summary>
public sealed class FieldStats
{
    public const int ChoiceCap = 500;

    public int MaxLength { get; set; }
    public long NonEmpty { get; set; }
    public SortedSet<string> Distinct { get; } = new(StringComparer.Ordinal);
    public bool DistinctOverflow { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }

    public void Add(string? text, object? typed)
    {
        if (text == null) return;
        NonEmpty++;
        int len = new StringInfo(text).LengthInTextElements;
        if (len > MaxLength) MaxLength = len;
        if (!DistinctOverflow)
        {
            Distinct.Add(text);
            if (Distinct.Count > ChoiceCap) DistinctOverflow = true;
        }
        decimal? n = typed switch { long l => l, decimal d => d, _ => null };
        if (n.HasValue)
        {
            if (Min == null || n < Min) Min = n;
            if (Max == null || n > Max) Max = n;
        }
    }

    public static FieldStats[] Create(MappingDefinition def) => def.Fields.Select(_ => new FieldStats()).ToArray();

    /// <summary>データを出さずにスクリプトだけ作るとき、コード変換表の変換後の値を選択肢候補にする。</summary>
    public static FieldStats[] FromDefinition(MappingDefinition def)
    {
        var stats = Create(def);
        for (int i = 0; i < def.Fields.Count; i++)
        {
            var f = def.Fields[i];
            foreach (var step in f.Transforms.Where(t => t.Kind == TransformKind.CodeMap))
            {
                var map = def.CodeMaps.FirstOrDefault(m => m.Name == step.Arg1);
                if (map == null) continue;
                foreach (var e in map.Entries.Where(e => e.To.Length > 0)) stats[i].Add(e.To, null);
            }
            stats[i].NonEmpty = 0;
        }
        return stats;
    }
}
