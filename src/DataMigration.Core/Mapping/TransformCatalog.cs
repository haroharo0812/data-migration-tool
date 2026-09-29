namespace DataMigration.Core.Mapping;

/// <summary>変換の種類ごとの表示名と引数の意味（画面の選択肢と説明に使う）。</summary>
public static class TransformCatalog
{
    public sealed record Info(TransformKind Kind, string Label, string? Arg1Label, string? Arg2Label, string Help);

    public static IReadOnlyList<Info> All { get; } =
    [
        new(TransformKind.Trim, "前後の空白を除去", null, null, "全角スペースも除去します"),
        new(TransformKind.TrimStart, "先頭の空白を除去", null, null, ""),
        new(TransformKind.TrimEnd, "末尾の空白を除去", null, null, "固定長の埋めスペースを消すときに使います"),
        new(TransformKind.Upper, "英字を大文字に", null, null, ""),
        new(TransformKind.Lower, "英字を小文字に", null, null, ""),
        new(TransformKind.ToHalfWidth, "全角英数記号→半角", null, null, "カナは変えません"),
        new(TransformKind.ToFullWidth, "半角英数記号→全角", null, null, ""),
        new(TransformKind.HalfKanaToFull, "半角カナ→全角カナ", null, null, "ｶﾞ はガ に合成します"),
        new(TransformKind.FullKanaToHalf, "全角カナ→半角カナ", null, null, "ひらがなも半角カナにします"),
        new(TransformKind.HiraganaToKatakana, "ひらがな→カタカナ", null, null, ""),
        new(TransformKind.Replace, "文字列の置換", "置換前", "置換後", ""),
        new(TransformKind.RegexReplace, "正規表現で置換", "パターン", "置換後", "例: パターン [-‐ー] 置換後 (空) でハイフン除去"),
        new(TransformKind.RemoveChars, "指定文字を除去", "除去する文字", null, "例: ,- （カンマとハイフンを除去）"),
        new(TransformKind.Substring, "部分文字列", "開始位置(1～)", "文字数(空=最後まで)", ""),
        new(TransformKind.PadLeft, "左を埋めて桁合わせ", "桁数", "埋め文字(既定0)", "例: 12 → 00012"),
        new(TransformKind.PadRight, "右を埋めて桁合わせ", "桁数", "埋め文字(既定空白)", ""),
        new(TransformKind.Prefix, "前に文字を付ける", "文字", null, ""),
        new(TransformKind.Suffix, "後ろに文字を付ける", "文字", null, ""),
        new(TransformKind.DefaultIfEmpty, "空なら既定値", "既定値", null, ""),
        new(TransformKind.EmptyIfValue, "指定値なら空にする", "値(|区切り)", null, "例: 0000/00/00|99999999"),
        new(TransformKind.RemoveNewLines, "改行を除去", "置換文字(空=除去)", null, ""),
        new(TransformKind.DateReformat, "日付の書式変換", "入力書式(空=自動)", "出力書式", "例: yyyyMMdd → yyyy/MM/dd、出力に「和暦」も可"),
        new(TransformKind.WarekiToSeireki, "和暦→西暦", "出力書式", null, "令和6年4月1日・R6.4.1・H31/04/30 に対応"),
        new(TransformKind.NumberReformat, "数値の書式変換", "出力書式", null, "例: #,##0 / 0.00 / 00000"),
        new(TransformKind.CodeMap, "コード変換表", "変換表の名前", null, "「コード変換表」タブで定義した表を使います"),
        new(TransformKind.Split, "区切って n 番目を取る", "区切り文字", "番号(1～)", "例: 「東京都 千代田区」を空白で区切り1番目"),
    ];

    public static Info Get(TransformKind k) => All.First(i => i.Kind == k);

    public static string Describe(TransformStep s)
    {
        var info = Get(s.Kind);
        var args = new List<string>();
        if (info.Arg1Label != null) args.Add(string.IsNullOrEmpty(s.Arg1) ? "(空)" : s.Arg1);
        if (info.Arg2Label != null) args.Add(string.IsNullOrEmpty(s.Arg2) ? "(空)" : s.Arg2);
        return args.Count == 0 ? info.Label : $"{info.Label}［{string.Join(" → ", args)}］";
    }

    public static string FormatLabel(OutputFormat f) => f switch
    {
        OutputFormat.Delimited => "区切りテキスト（CSV/TSV）",
        OutputFormat.FixedWidth => "固定長テキスト",
        OutputFormat.Json => "JSON（配列）",
        OutputFormat.JsonLines => "JSON Lines（1行1件）",
        OutputFormat.Xml => "XML",
        OutputFormat.SqlInsert => "SQL INSERT 文",
        OutputFormat.SqlTable => "SQL Server テーブルへ直接",
        OutputFormat.SharePointList => "SharePoint リスト（CSV＋PnP.PowerShell）",
        OutputFormat.Dataverse => "Dataverse テーブル（CSV＋Web API スクリプト）",
        _ => f.ToString(),
    };

    public static string DefaultExtension(OutputFormat f) => f switch
    {
        OutputFormat.Delimited => ".csv",
        OutputFormat.FixedWidth => ".dat",
        OutputFormat.Json => ".json",
        OutputFormat.JsonLines => ".jsonl",
        OutputFormat.Xml => ".xml",
        OutputFormat.SqlInsert => ".sql",
        OutputFormat.SharePointList or OutputFormat.Dataverse => ".csv",
        _ => "",
    };

    public static string TypeLabel(FieldType t) => t switch
    {
        FieldType.Text => "文字列",
        FieldType.Integer => "整数",
        FieldType.Decimal => "小数",
        FieldType.Date => "日付",
        FieldType.DateTime => "日時",
        FieldType.Boolean => "真偽",
        _ => t.ToString(),
    };

    public static string OperatorLabel(FilterOperator o) => o switch
    {
        FilterOperator.Equals => "等しい",
        FilterOperator.NotEquals => "等しくない",
        FilterOperator.Contains => "含む",
        FilterOperator.NotContains => "含まない",
        FilterOperator.StartsWith => "で始まる",
        FilterOperator.IsEmpty => "空",
        FilterOperator.IsNotEmpty => "空でない",
        FilterOperator.GreaterThan => "より大きい",
        FilterOperator.LessThan => "より小さい",
        FilterOperator.InList => "いずれか(|区切り)",
        FilterOperator.Regex => "正規表現に一致",
        _ => o.ToString(),
    };
}
