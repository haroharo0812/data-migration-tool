namespace DataMigration.Core.Analysis;

/// <summary>推定した型の分類。</summary>
public enum InferredKind
{
    Empty,
    Boolean,
    Integer,
    Decimal,
    Date,
    DateTime,
    Text,
}

public sealed class ValueCount
{
    public string Value { get; set; } = "";
    public long Count { get; set; }
}

/// <summary>1列分の解析結果（JSON で履歴に保存する）。</summary>
public sealed class ColumnProfile
{
    public int Ordinal { get; set; }
    public string Name { get; set; } = "";
    public long Total { get; set; }
    public long NullCount { get; set; }
    public long NonNullCount => Total - NullCount;
    public double NullRate => Total == 0 ? 0 : (double)NullCount / Total;
    /// <summary>ユニーク値の数（DistinctCapped なら下限値）。</summary>
    public long DistinctCount { get; set; }
    public bool DistinctCapped { get; set; }
    public int MinLength { get; set; }
    public int MaxLength { get; set; }
    public int MaxBytesSjis { get; set; }
    public int MaxBytesUtf8 { get; set; }
    public string? MinValue { get; set; }
    public string? MaxValue { get; set; }

    public InferredKind Kind { get; set; }
    public string SqlType { get; set; } = "";
    /// <summary>日付と判定したときの入力書式（全件がこの書式で読めた）。</summary>
    public string? DateFormat { get; set; }
    public List<string> DateFormatsMatched { get; set; } = [];
    public int DecimalPrecision { get; set; }
    public int DecimalScale { get; set; }
    public bool IsKeyCandidate { get; set; }
    public bool LooksLikeCode { get; set; }

    public long LeadingZeroCount { get; set; }
    public long ThousandsSeparatorCount { get; set; }
    public long WhitespaceEdgeCount { get; set; }
    public long NewLineCount { get; set; }
    public long FullWidthAlnumCount { get; set; }
    public long HalfWidthKanaCount { get; set; }
    public long VendorCharCount { get; set; }
    public long NotSjisCount { get; set; }
    public string? VendorCharSamples { get; set; }
    public string? NotSjisSamples { get; set; }
    public bool FixedLength => MinLength == MaxLength && NonNullCount > 0;

    public List<ValueCount> TopValues { get; set; } = [];
    public List<ValueCount> TopPatterns { get; set; } = [];
    public List<string> Samples { get; set; } = [];
    public List<string> Notes { get; set; } = [];

    public string KindLabel => Kind switch
    {
        InferredKind.Empty => "全件空",
        InferredKind.Boolean => "真偽",
        InferredKind.Integer => "整数",
        InferredKind.Decimal => "小数",
        InferredKind.Date => "日付",
        InferredKind.DateTime => "日時",
        _ => "文字列",
    };
}

public sealed class TableProfile
{
    public string Source { get; set; } = "";
    public long RowCount { get; set; }
    public long? SampleLimit { get; set; }
    public DateTime AnalyzedAt { get; set; }
    public long ElapsedMs { get; set; }
    public List<ColumnProfile> Columns { get; set; } = [];
    public List<string> KeyCandidates => Columns.Where(c => c.IsKeyCandidate).Select(c => c.Name).ToList();
    public string SuggestedDdl { get; set; } = "";
    public List<string> Findings { get; set; } = [];
}
