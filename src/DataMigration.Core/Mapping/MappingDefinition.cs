namespace DataMigration.Core.Mapping;

/// <summary>出力形式（移行先がインポートできる形）。</summary>
public enum OutputFormat
{
    Delimited,
    FixedWidth,
    Json,
    JsonLines,
    Xml,
    SqlInsert,
    SqlTable,
    SharePointList,
    Dataverse,
}

public enum QuoteMode
{
    /// <summary>区切り・囲み・改行を含む値だけ囲む。</summary>
    AsNeeded,
    /// <summary>全項目を囲む。</summary>
    Always,
    /// <summary>文字列型の項目だけ囲む（数値・日付は囲まない）。</summary>
    TextOnly,
    /// <summary>囲まない。</summary>
    Never,
}

public enum NewLineKind { CrLf, Lf, Cr, None }

public enum SourceKind
{
    /// <summary>取込テーブルの列をそのまま使う。</summary>
    Column,
    /// <summary>固定値。</summary>
    Constant,
    /// <summary>{列名} を埋め込んだひな形（例: "{姓} {名}"）。</summary>
    Template,
    /// <summary>出力行の連番。</summary>
    RowNumber,
    /// <summary>出力日時。</summary>
    Now,
}

public enum FieldType { Text, Integer, Decimal, Date, DateTime, Boolean }

public enum Align { Left, Right }

public enum OverflowAction
{
    /// <summary>エラーにする（行ごと除外）。</summary>
    Error,
    /// <summary>桁（バイト）に収まるよう切り詰める。</summary>
    Truncate,
}

public enum ErrorRowAction
{
    /// <summary>エラー行は出力せず、エラーファイルへ書く。</summary>
    Skip,
    /// <summary>エラーの項目を空にして出力し、エラーファイルにも書く。</summary>
    OutputBlank,
    /// <summary>最初のエラーで出力を止める。</summary>
    Abort,
}

public enum TransformKind
{
    Trim,
    TrimStart,
    TrimEnd,
    Upper,
    Lower,
    ToHalfWidth,
    ToFullWidth,
    HalfKanaToFull,
    FullKanaToHalf,
    HiraganaToKatakana,
    Replace,
    RegexReplace,
    RemoveChars,
    Substring,
    PadLeft,
    PadRight,
    Prefix,
    Suffix,
    DefaultIfEmpty,
    EmptyIfValue,
    RemoveNewLines,
    DateReformat,
    WarekiToSeireki,
    NumberReformat,
    CodeMap,
    Split,
}

/// <summary>変換の1段。Arg1/Arg2 の意味は種類ごとに TransformCatalog を参照。</summary>
public sealed class TransformStep
{
    public TransformKind Kind { get; set; }
    public string Arg1 { get; set; } = "";
    public string Arg2 { get; set; } = "";

    public TransformStep Clone() => new() { Kind = Kind, Arg1 = Arg1, Arg2 = Arg2 };
    public override string ToString() => TransformCatalog.Describe(this);
}

/// <summary>出力する1項目の定義。</summary>
public sealed class OutputField
{
    /// <summary>出力上の項目名（ヘッダー・表示名）。</summary>
    public string Name { get; set; } = "";
    /// <summary>
    /// 移行先の内部名。SharePoint の InternalName・Dataverse のスキーマ名の元になる（英数字）。
    /// 空なら項目名から自動で作る。
    /// </summary>
    public string ApiName { get; set; } = "";
    public SourceKind SourceKind { get; set; } = SourceKind.Column;
    /// <summary>Column=列名、Constant=値、Template=ひな形。</summary>
    public string Source { get; set; } = "";
    public List<TransformStep> Transforms { get; set; } = [];
    public FieldType Type { get; set; } = FieldType.Text;
    /// <summary>出力書式（日付: yyyyMMdd・和暦、数値: 0.00、真偽: "1|0"）。</summary>
    public string Format { get; set; } = "";
    /// <summary>日付・数値として読み取るときの入力書式（空なら自動判定）。「|」で複数指定可。</summary>
    public string InputFormat { get; set; } = "";
    /// <summary>最大長（文字数）。0 なら無制限。固定長ではバイト数。</summary>
    public int Length { get; set; }
    /// <summary>小数の桁（Dataverse・SQL の列定義に使う）。</summary>
    public int Scale { get; set; }
    public bool Required { get; set; }
    public string DefaultValue { get; set; } = "";
    public OverflowAction Overflow { get; set; } = OverflowAction.Error;
    /// <summary>固定長の寄せ（数値は右寄せが普通）。</summary>
    public Align Align { get; set; } = Align.Left;
    /// <summary>固定長の埋め文字（空ならスペース）。</summary>
    public string PadChar { get; set; } = "";
    /// <summary>SharePoint/Dataverse で選択肢列として作る（コード変換後の値が選択肢になる）。</summary>
    public bool AsChoice { get; set; }

    public OutputField Clone() => new()
    {
        Name = Name,
        ApiName = ApiName,
        SourceKind = SourceKind,
        Source = Source,
        Transforms = Transforms.Select(t => t.Clone()).ToList(),
        Type = Type,
        Format = Format,
        InputFormat = InputFormat,
        Length = Length,
        Scale = Scale,
        Required = Required,
        DefaultValue = DefaultValue,
        Overflow = Overflow,
        Align = Align,
        PadChar = PadChar,
        AsChoice = AsChoice,
    };
}

public enum FilterOperator
{
    Equals,
    NotEquals,
    Contains,
    NotContains,
    StartsWith,
    IsEmpty,
    IsNotEmpty,
    GreaterThan,
    LessThan,
    InList,
    Regex,
}

/// <summary>出力対象を絞る条件（元の値に対して評価し、すべて満たした行を出す）。</summary>
public sealed class FilterCondition
{
    public string Column { get; set; } = "";
    public FilterOperator Operator { get; set; } = FilterOperator.Equals;
    public string Value { get; set; } = "";
}

/// <summary>コード変換表（旧コード → 新コード）。</summary>
public sealed class CodeMapTable
{
    public string Name { get; set; } = "";
    public List<CodeMapEntry> Entries { get; set; } = [];
    /// <summary>表に無い値の扱い: Keep=そのまま、Empty=空、Error=エラー、Default=既定値。</summary>
    public string Unmatched { get; set; } = "Keep";
    public string UnmatchedValue { get; set; } = "";
}

public sealed class CodeMapEntry
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

/// <summary>出力形式の設定。</summary>
public sealed class OutputSettings
{
    public OutputFormat Format { get; set; } = OutputFormat.Delimited;
    public string Encoding { get; set; } = Text.TextEncodings.Utf8Bom;
    public NewLineKind NewLine { get; set; } = NewLineKind.CrLf;
    public bool Header { get; set; } = true;
    public string Delimiter { get; set; } = ",";
    public string Quote { get; set; } = "\"";
    public QuoteMode QuoteMode { get; set; } = QuoteMode.AsNeeded;
    /// <summary>空・NULL を出力するときの文字（例: 空文字、NULL、\N）。</summary>
    public string NullText { get; set; } = "";
    /// <summary>{name} {yyyyMMdd} {HHmmss} {seq} を置き換える。拡張子を省略すると形式から決める。</summary>
    public string FileNameTemplate { get; set; } = "{name}_{yyyyMMdd}_{HHmmss}";
    /// <summary>N 行ごとにファイルを分ける（0 なら分けない）。</summary>
    public long SplitRows { get; set; }
    public bool JsonIndented { get; set; }
    public string XmlRootName { get; set; } = "Rows";
    public string XmlRowName { get; set; } = "Row";
    /// <summary>SQL INSERT・SQL テーブル・SharePoint リスト名・Dataverse 表示名に使う。</summary>
    public string TargetTable { get; set; } = "";
    /// <summary>移行先の英数字の名前（SharePoint のリスト URL・Dataverse のテーブルのスキーマ名）。空なら自動。</summary>
    public string TargetApiName { get; set; } = "";
    public bool SqlIncludeCreate { get; set; } = true;
    public int SqlRowsPerInsert { get; set; } = 500;
    /// <summary>SQL テーブル出力の接続先（空なら管理DBと同じ）。</summary>
    public string TargetConnectionString { get; set; } = "";
    public bool TruncateTarget { get; set; } = true;
    public ErrorRowAction ErrorRows { get; set; } = ErrorRowAction.Skip;
    /// <summary>ファイル末尾に EOF(0x1A) を付ける（古い取込プログラム向け）。</summary>
    public bool AppendEof { get; set; }

    // --- Power Platform ---
    /// <summary>SharePoint サイト URL（https://tenant.sharepoint.com/sites/xxx）。</summary>
    public string SharePointSiteUrl { get; set; } = "";
    /// <summary>PnP.PowerShell で使う Entra ID アプリのクライアントID。</summary>
    public string SharePointClientId { get; set; } = "";
    /// <summary>Title 列に入れる項目名（空なら先頭項目）。</summary>
    public string SharePointTitleField { get; set; } = "";
    /// <summary>Dataverse 環境 URL（https://org.crm7.dynamics.com/）。</summary>
    public string DataverseUrl { get; set; } = "";
    /// <summary>発行者のプレフィックス（new など、アンダースコアは付けない）。</summary>
    public string DataversePrefix { get; set; } = "new";
    /// <summary>追加先のソリューション一意名（空なら既定ソリューション）。</summary>
    public string DataverseSolution { get; set; } = "";
    /// <summary>主列（プライマリ名）に使う項目名（空なら先頭項目）。</summary>
    public string DataversePrimaryField { get; set; } = "";
    /// <summary>$batch 1回で送る件数（上限1000）。</summary>
    public int DataverseBatchSize { get; set; } = 500;
    /// <summary>表示名などのラベルの言語コード（日本語=1041）。</summary>
    public int DataverseLanguageCode { get; set; } = 1041;
}

/// <summary>③ 変換定義（1つの移行先ファイル/テーブルを作るための設定一式）。</summary>
public sealed class MappingDefinition
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>元データ（取込済みテーブル）。</summary>
    public string SourceTable { get; set; } = "";
    public List<OutputField> Fields { get; set; } = [];
    public List<FilterCondition> Filters { get; set; } = [];
    /// <summary>並び順（元の列名。先頭に - を付けると降順）。空なら取込順。</summary>
    public List<string> OrderBy { get; set; } = [];
    public List<CodeMapTable> CodeMaps { get; set; } = [];
    public OutputSettings Output { get; set; } = new();
    /// <summary>重複を除く基準の出力項目名（空なら除かない）。</summary>
    public List<string> DistinctBy { get; set; } = [];

    public MappingDefinition Clone() =>
        System.Text.Json.JsonSerializer.Deserialize<MappingDefinition>(
            System.Text.Json.JsonSerializer.Serialize(this, JsonDefaults.Compact), JsonDefaults.Options)!;
}
