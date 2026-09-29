using DataMigration.Core.Mapping;

namespace DataMigration.Core.Samples;

/// <summary>サンプルの顧客マスタを移行先向けに変換する定義の例（画面の初期表示・動作確認用）。</summary>
public static class SampleMappings
{
    public static MappingDefinition Customers(string sourceTable, OutputFormat format)
    {
        var def = new MappingDefinition
        {
            Name = format switch
            {
                OutputFormat.SharePointList => "顧客_SharePoint",
                OutputFormat.Dataverse => "顧客_Dataverse",
                OutputFormat.FixedWidth => "顧客_固定長",
                OutputFormat.SqlTable => "顧客_SQLテーブル",
                OutputFormat.Json or OutputFormat.JsonLines => "顧客_JSON",
                _ => "顧客_新基幹CSV",
            },
            Description = "旧販売管理の顧客マスタを移行先向けに整形する（削除済みは除外）",
            SourceTable = sourceTable,
            Filters = [new FilterCondition { Column = "削除ﾌﾗｸﾞ", Operator = FilterOperator.Equals, Value = "0" }],
            OrderBy = ["顧客CD"],
            CodeMaps =
            [
                new CodeMapTable
                {
                    Name = "取引区分",
                    Unmatched = "Error",
                    Entries =
                    [
                        new() { From = "01", To = "一般" },
                        new() { From = "02", To = "特約店" },
                        new() { From = "03", To = "代理店" },
                        new() { From = "09", To = "休眠" },
                    ],
                },
            ],
            Fields =
            [
                new() { Name = "顧客コード", ApiName = "customercode", Source = "顧客CD", Required = true, Length = 6 },
                new() { Name = "顧客名", ApiName = "customername", Source = "顧客名", Length = 100, Transforms = [new() { Kind = TransformKind.Trim }] },
                new() { Name = "顧客名カナ", ApiName = "customerkana", Source = "顧客名ｶﾅ", Length = 100, Transforms = [new() { Kind = TransformKind.HalfKanaToFull }] },
                new() { Name = "郵便番号", ApiName = "zipcode", Source = "郵便番号", Length = 8 },
                new() { Name = "住所", ApiName = "address", Source = "住所", Length = 200, Transforms = [new() { Kind = TransformKind.Trim }] },
                new() { Name = "電話番号", ApiName = "phone", Source = "電話番号", Length = 20, Transforms = [new() { Kind = TransformKind.ToHalfWidth }] },
                new() { Name = "取引区分", ApiName = "tradetype", Source = "取引区分", AsChoice = true, Transforms = [new() { Kind = TransformKind.CodeMap, Arg1 = "取引区分" }] },
                new() { Name = "与信限度額", ApiName = "creditlimit", Source = "与信限度額", Type = FieldType.Integer },
                new() { Name = "登録日", ApiName = "registeredon", Source = "登録日", Type = FieldType.Date, InputFormat = "yyyyMMdd", Format = "yyyy/MM/dd" },
                new() { Name = "最終取引日", ApiName = "lasttradeon", Source = "最終取引日", Type = FieldType.Date, InputFormat = "yyyy/MM/dd", Format = "yyyy/MM/dd" },
                new() { Name = "担当者生年月日", ApiName = "contactbirthday", Source = "担当者生年月日", Type = FieldType.Date, InputFormat = "和暦", Format = "yyyy/MM/dd" },
                new() { Name = "備考", ApiName = "note", Source = "備考", Length = 500, Transforms = [new() { Kind = TransformKind.RemoveNewLines, Arg1 = " " }] },
            ],
        };
        def.Output.Format = format;
        def.Output.TargetTable = format switch
        {
            OutputFormat.SharePointList => "顧客一覧",
            OutputFormat.Dataverse => "移行顧客",
            OutputFormat.SqlTable => "out.顧客",
            _ => "顧客",
        };
        def.Output.TargetApiName = "customer";
        def.Output.FileNameTemplate = "{name}_{yyyyMMdd}";
        def.Output.SharePointTitleField = "顧客名";
        def.Output.DataversePrimaryField = "顧客名";
        if (format == OutputFormat.FixedWidth)
        {
            def.Output.Encoding = Text.TextEncodings.ShiftJis;
            def.Output.Header = false;
            foreach (var f in def.Fields)
            {
                f.Overflow = OverflowAction.Truncate;
                if (f.Length == 0) f.Length = f.Type switch { FieldType.Integer => 11, FieldType.Date => 10, _ => 20 };
                f.Length = f.Name switch { "顧客名" or "顧客名カナ" => 60, "住所" => 120, "備考" => 100, _ => f.Length };
                if (f.Type == FieldType.Integer) { f.Align = Align.Right; f.PadChar = "0"; }
            }
        }
        return def;
    }
}
