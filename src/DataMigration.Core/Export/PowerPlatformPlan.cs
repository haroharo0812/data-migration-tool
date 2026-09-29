using DataMigration.Core.Mapping;

namespace DataMigration.Core.Export;

/// <summary>SharePoint / Dataverse に作る列の種類。</summary>
public enum PpColumnKind
{
    Text,
    MultiLineText,
    WholeNumber,
    Decimal,
    DateOnly,
    DateTime,
    Boolean,
    Choice,
}

/// <summary>移行先に作る1列の計画（どの型で、長さ・選択肢はいくつか）。</summary>
public sealed class PpColumn
{
    public required OutputField Field { get; init; }
    public required string ApiName { get; init; }
    public required string DisplayName { get; init; }
    public PpColumnKind Kind { get; set; }
    public int MaxLength { get; set; }
    public int Decimals { get; set; }
    public List<string> Choices { get; set; } = [];
    public bool Required { get; set; }
    /// <summary>SharePoint の Title 列 / Dataverse の主列に入れる項目。</summary>
    public bool IsPrimary { get; set; }
    public List<string> Warnings { get; } = [];

    public string KindLabel => Kind switch
    {
        PpColumnKind.Text => "1行テキスト",
        PpColumnKind.MultiLineText => "複数行テキスト",
        PpColumnKind.WholeNumber => "整数",
        PpColumnKind.Decimal => "小数",
        PpColumnKind.DateOnly => "日付のみ",
        PpColumnKind.DateTime => "日付と時刻",
        PpColumnKind.Boolean => "はい/いいえ",
        PpColumnKind.Choice => "選択肢",
        _ => Kind.ToString(),
    };
}

/// <summary>出力項目と実データの実績から、SharePoint/Dataverse の列構成を決める。</summary>
public static class PowerPlatformPlan
{
    /// <summary>SharePoint の1行テキストの上限（文字）。</summary>
    public const int SharePointTextMax = 255;
    /// <summary>Dataverse の文字列列の上限（文字）。</summary>
    public const int DataverseTextMax = 4000;
    /// <summary>Dataverse の複数行テキストの上限（文字）。</summary>
    public const int DataverseMemoMax = 1_048_576;
    /// <summary>Dataverse の整数列の範囲。</summary>
    public const long IntMin = int.MinValue, IntMax = int.MaxValue;
    /// <summary>Dataverse の小数列の範囲（±1000億）。</summary>
    public const decimal DecimalLimit = 100_000_000_000m;

    /// <summary>選択肢の並び。コード変換表を使う項目は表の順（01,02,…の順）、それ以外は出現値の文字順。</summary>
    internal static List<string> OrderChoices(MappingDefinition def, OutputField f, IEnumerable<string> values)
    {
        var set = values.ToHashSet(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var step in f.Transforms.Where(t => t.Kind == TransformKind.CodeMap))
        {
            var map = def.CodeMaps.FirstOrDefault(m => m.Name == step.Arg1);
            if (map == null) continue;
            foreach (var e in map.Entries)
                if (set.Remove(e.To)) ordered.Add(e.To);
        }
        ordered.AddRange(set.OrderBy(v => v, StringComparer.Ordinal));
        return ordered;
    }

    public static List<PpColumn> Build(MappingDefinition def, FieldStats[] stats, bool dataverse)
    {
        MappingFactory.AssignApiNames(def.Fields);
        var primaryName = dataverse ? def.Output.DataversePrimaryField : def.Output.SharePointTitleField;
        int primaryIndex = def.Fields.FindIndex(f => f.Name == primaryName);
        if (primaryIndex < 0) primaryIndex = def.Fields.FindIndex(f => f.Type == FieldType.Text && !f.AsChoice);
        if (primaryIndex < 0) primaryIndex = 0;

        var list = new List<PpColumn>();
        for (int i = 0; i < def.Fields.Count; i++)
        {
            var f = def.Fields[i];
            var s = i < stats.Length ? stats[i] : new FieldStats();
            var c = new PpColumn
            {
                Field = f,
                ApiName = f.ApiName,
                DisplayName = f.Name,
                Required = f.Required,
                IsPrimary = i == primaryIndex,
            };
            int observed = Math.Max(s.MaxLength, f.Length);
            switch (f.Type)
            {
                case FieldType.Integer:
                    c.Kind = PpColumnKind.WholeNumber;
                    if (dataverse && (s.Min < IntMin || s.Max > IntMax))
                    {
                        c.Kind = PpColumnKind.Decimal;
                        c.Decimals = 0;
                        c.Warnings.Add("整数列の範囲（±約21億）を超える値があるため小数列（小数0桁）にします");
                    }
                    break;
                case FieldType.Decimal:
                    c.Kind = PpColumnKind.Decimal;
                    c.Decimals = Math.Clamp(f.Scale, 0, 10);
                    if (dataverse && (s.Min < -DecimalLimit || s.Max > DecimalLimit))
                        c.Warnings.Add("Dataverse の小数列の範囲（±1000億）を超える値があります");
                    break;
                case FieldType.Date:
                    c.Kind = PpColumnKind.DateOnly;
                    break;
                case FieldType.DateTime:
                    c.Kind = PpColumnKind.DateTime;
                    break;
                case FieldType.Boolean:
                    c.Kind = PpColumnKind.Boolean;
                    break;
                default:
                    if (f.AsChoice && !c.IsPrimary)
                    {
                        if (s.DistinctOverflow)
                        {
                            c.Kind = PpColumnKind.Text;
                            c.Warnings.Add($"値の種類が {FieldStats.ChoiceCap} を超えるため選択肢にせず1行テキストにします");
                        }
                        else
                        {
                            c.Kind = PpColumnKind.Choice;
                            c.Choices = OrderChoices(def, f, s.Distinct);
                            if (c.Choices.Count == 0) c.Warnings.Add("選択肢の候補がありません（データ出力後に作り直してください）");
                        }
                    }
                    else
                    {
                        int limit = dataverse ? DataverseTextMax : SharePointTextMax;
                        if (observed > limit && !c.IsPrimary) c.Kind = PpColumnKind.MultiLineText;
                        else c.Kind = PpColumnKind.Text;
                        if (observed > limit && c.IsPrimary)
                            c.Warnings.Add($"{(dataverse ? "主列" : "タイトル列")}は {limit} 文字までです。超える値は取込時にエラーになります");
                    }
                    c.MaxLength = c.Kind == PpColumnKind.Choice ? 0
                        : c.Kind == PpColumnKind.MultiLineText
                        ? (dataverse ? Math.Min(DataverseMemoMax, Math.Max(observed, 2000)) : 0)
                        : Math.Clamp(observed == 0 ? 100 : observed, 1, dataverse ? DataverseTextMax : SharePointTextMax);
                    break;
            }
            if (c.IsPrimary && c.Kind != PpColumnKind.Text)
            {
                // 主列（タイトル）は文字列でなければならないので、型付きの項目なら文字列として入れる
                c.Warnings.Add("主列（タイトル）は文字列として登録します");
                c.Kind = PpColumnKind.Text;
                c.MaxLength = Math.Clamp(Math.Max(observed, 20), 1, dataverse ? DataverseTextMax : SharePointTextMax);
            }
            list.Add(c);
        }
        return list;
    }
}
