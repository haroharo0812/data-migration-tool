using DataMigration.Core.Analysis;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;

namespace DataMigration.Tests;

public class RowConverterTests
{
    static RowConverterTests() => TextEncodings.EnsureRegistered();

    private static readonly string[] Cols = ["CD", "姓", "名", "金額", "日付", "区分", "カナ"];

    private static MappingDefinition Def(params OutputField[] fields) => new() { Name = "t", Fields = [.. fields] };

    private static ConvertedRow Run(OutputField f, string? value, MappingDefinition? def = null, string col = "CD")
    {
        def ??= Def(f);
        if (def.Fields.Count == 0) def.Fields.Add(f);
        f.Source = string.IsNullOrEmpty(f.Source) ? col : f.Source;
        var conv = new RowConverter(def, Cols);
        var src = new string?[Cols.Length];
        src[Array.IndexOf(Cols, f.Source)] = value;
        return conv.Convert(src, 1);
    }

    private static OutputField F(params TransformStep[] steps) => new() { Name = "x", Source = "CD", Transforms = [.. steps] };
    private static TransformStep T(TransformKind k, string a1 = "", string a2 = "") => new() { Kind = k, Arg1 = a1, Arg2 = a2 };

    [Theory]
    [InlineData(TransformKind.Trim, "", "", "　a b ", "a b")]
    [InlineData(TransformKind.Upper, "", "", "abc", "ABC")]
    [InlineData(TransformKind.ToHalfWidth, "", "", "ＡＢ１", "AB1")]
    [InlineData(TransformKind.HalfKanaToFull, "", "", "ｶﾞｽ", "ガス")]
    [InlineData(TransformKind.FullKanaToHalf, "", "", "ガス", "ｶﾞｽ")]
    [InlineData(TransformKind.Replace, "-", "", "03-1234", "031234")]
    [InlineData(TransformKind.RegexReplace, @"[^\d]", "", "〒100-0001", "1000001")]
    [InlineData(TransformKind.RemoveChars, ",-", "", "1,000-", "1000")]
    [InlineData(TransformKind.Substring, "2", "3", "abcdef", "bcd")]
    [InlineData(TransformKind.Substring, "5", "", "abcdef", "ef")]
    [InlineData(TransformKind.PadLeft, "5", "", "12", "00012")]
    [InlineData(TransformKind.PadRight, "4", "*", "ab", "ab**")]
    [InlineData(TransformKind.Prefix, "C-", "", "01", "C-01")]
    [InlineData(TransformKind.Suffix, "様", "", "山田", "山田様")]
    [InlineData(TransformKind.DefaultIfEmpty, "未設定", "", "", "未設定")]
    [InlineData(TransformKind.RemoveNewLines, " ", "", "a\r\nb\nc", "a b c")]
    [InlineData(TransformKind.DateReformat, "yyyyMMdd", "yyyy/MM/dd", "20240401", "2024/04/01")]
    [InlineData(TransformKind.DateReformat, "", "和暦", "2024-04-01", "令和6年4月1日")]
    [InlineData(TransformKind.WarekiToSeireki, "yyyyMMdd", "", "R6.4.1", "20240401")]
    [InlineData(TransformKind.NumberReformat, "#,##0", "", "1234567", "1,234,567")]
    [InlineData(TransformKind.Split, " ", "2", "東京都 千代田区", "千代田区")]
    [InlineData(TransformKind.HiraganaToKatakana, "", "", "やまだ", "ヤマダ")]
    public void 変換の各種類(TransformKind kind, string a1, string a2, string input, string expected)
    {
        var r = Run(F(T(kind, a1, a2)), input);
        Assert.False(r.HasError, string.Join(",", r.Errors.Select(e => e.Reason)));
        Assert.Equal(expected, r.Text[0]);
    }

    [Fact]
    public void 指定値なら空にする() => Assert.Null(Run(F(T(TransformKind.EmptyIfValue, "00000000|99999999")), "99999999").Text[0]);

    [Fact]
    public void 変換は順に適用される()
    {
        var r = Run(F(T(TransformKind.Trim), T(TransformKind.ToHalfWidth), T(TransformKind.PadLeft, "6")), " １２ ");
        Assert.Equal("000012", r.Text[0]);
    }

    [Fact]
    public void 日付として読めなければエラー()
    {
        var r = Run(F(T(TransformKind.DateReformat, "yyyyMMdd", "yyyy-MM-dd")), "2024/04/01");
        Assert.True(r.HasError);
        Assert.Null(r.Text[0]);
        Assert.Equal("2024/04/01", r.Errors[0].Value);
    }

    [Fact]
    public void 整数型は桁区切りを外して書式を当てる()
    {
        var f = new OutputField { Name = "x", Source = "金額", Type = FieldType.Integer, Format = "0000000" };
        var r = Run(f, "12,345", col: "金額");
        Assert.Equal("0012345", r.Text[0]);
        Assert.Equal(12345L, r.Typed[0]);
    }

    [Fact]
    public void 小数型は桁で丸める()
    {
        var f = new OutputField { Name = "x", Source = "金額", Type = FieldType.Decimal, Scale = 1 };
        var r = Run(f, "1.25", col: "金額");
        Assert.Equal("1.3", r.Text[0]);
        Assert.Equal(1.3m, r.Typed[0]);
    }

    [Fact]
    public void 整数でなければエラー()
    {
        var f = new OutputField { Name = "x", Source = "金額", Type = FieldType.Integer };
        Assert.Contains("整数", Run(f, "1.5", col: "金額").Errors[0].Reason);
    }

    [Fact]
    public void 日付型は入力書式で読み出力書式で書く()
    {
        var f = new OutputField { Name = "x", Source = "日付", Type = FieldType.Date, InputFormat = "yyyyMMdd|yyyy/MM/dd", Format = "yyyy年M月d日" };
        Assert.Equal("2024年4月1日", Run(f, "2024/04/01", col: "日付").Text[0]);
        Assert.Equal(new DateTime(2024, 4, 1), Run(f, "20240401", col: "日付").Typed[0]);
    }

    [Fact]
    public void 真偽型の書式()
    {
        var f = new OutputField { Name = "x", Source = "区分", Type = FieldType.Boolean, Format = "有効|無効" };
        Assert.Equal("有効", Run(f, "1", col: "区分").Text[0]);
        Assert.Equal("無効", Run(f, "false", col: "区分").Text[0]);
        Assert.True(Run(f, "maybe", col: "区分").HasError);
    }

    [Fact]
    public void 必須項目が空ならエラー() => Assert.Contains("必須", Run(new OutputField { Name = "x", Source = "CD", Required = true }, null).Errors[0].Reason);

    [Fact]
    public void 既定値で必須を満たす() => Assert.Equal("N/A", Run(new OutputField { Name = "x", Source = "CD", Required = true, DefaultValue = "N/A" }, "").Text[0]);

    [Fact]
    public void 桁あふれは文字数でエラーか切り詰め()
    {
        Assert.Contains("桁あふれ", Run(new OutputField { Name = "x", Source = "CD", Length = 3 }, "abcd").Errors[0].Reason);
        Assert.Equal("abc", Run(new OutputField { Name = "x", Source = "CD", Length = 3, Overflow = OverflowAction.Truncate }, "abcd").Text[0]);
    }

    [Fact]
    public void 固定長の桁あふれはバイト数で数える()
    {
        var f = new OutputField { Name = "x", Source = "CD", Length = 4, Overflow = OverflowAction.Truncate };
        var def = Def(f);
        def.Output.Format = OutputFormat.FixedWidth;
        def.Output.Encoding = TextEncodings.ShiftJis;
        Assert.Equal("あい", Run(f, "あいう", def).Text[0]);
        var f2 = new OutputField { Name = "x", Source = "CD", Length = 3, Overflow = OverflowAction.Truncate };
        var def2 = Def(f2);
        def2.Output.Format = OutputFormat.FixedWidth;
        def2.Output.Encoding = TextEncodings.ShiftJis;
        Assert.Equal("あ", Run(f2, "あいう", def2).Text[0]); // 全角の途中で切らない
    }

    [Fact]
    public void コード変換表の未登録値の扱い()
    {
        foreach (var (mode, expectError, expected) in new[] { ("Keep", false, "99"), ("Empty", false, null), ("Error", true, null), ("Default", false, "その他") })
        {
            var def = new MappingDefinition
            {
                Name = "t",
                CodeMaps = [new CodeMapTable { Name = "区分", Unmatched = mode, UnmatchedValue = "その他", Entries = [new() { From = "01", To = "一般" }] }],
            };
            var f = F(T(TransformKind.CodeMap, "区分"));
            def.Fields.Add(f);
            Assert.Equal("一般", Run(f, "01", def).Text[0]);
            var r = Run(f, "99", def);
            Assert.Equal(expectError, r.HasError);
            Assert.Equal(expected, r.Text[0]);
        }
    }

    [Fact]
    public void 定数とひな形と連番()
    {
        var def = Def(
            new OutputField { Name = "a", SourceKind = SourceKind.Constant, Source = "JP" },
            new OutputField { Name = "b", SourceKind = SourceKind.Template, Source = "{姓} {名}様" },
            new OutputField { Name = "c", SourceKind = SourceKind.RowNumber });
        var conv = new RowConverter(def, Cols);
        var r = conv.Convert([null, "山田", "太郎", null, null, null, null], 42);
        Assert.Equal(["JP", "山田 太郎様", "42"], r.Text);
    }

    [Fact]
    public void 定義の誤りはまとめて報告する()
    {
        var def = Def(
            new OutputField { Name = "a", Source = "無い列" },
            new OutputField { Name = "b", Source = "CD", Transforms = [T(TransformKind.RegexReplace, "[")] },
            new OutputField { Name = "c", Source = "CD", Transforms = [T(TransformKind.CodeMap, "無い表")] });
        var ex = Assert.Throws<MappingException>(() => new RowConverter(def, Cols));
        Assert.Equal(3, ex.Problems.Count);
    }

    [Theory]
    [InlineData(FilterOperator.Equals, "01", "01", true)]
    [InlineData(FilterOperator.NotEquals, "01", "01", false)]
    [InlineData(FilterOperator.Contains, "株式", "株式会社A", true)]
    [InlineData(FilterOperator.StartsWith, "A", "ABC", true)]
    [InlineData(FilterOperator.IsEmpty, "", null, true)]
    [InlineData(FilterOperator.IsNotEmpty, "", "x", true)]
    [InlineData(FilterOperator.InList, "01|02", "02", true)]
    [InlineData(FilterOperator.InList, "01|02", "03", false)]
    [InlineData(FilterOperator.Regex, @"^\d{3}$", "123", true)]
    [InlineData(FilterOperator.GreaterThan, "100", "1,000", true)]
    [InlineData(FilterOperator.LessThan, "2024/04/01", "20240331", true)]
    [InlineData(FilterOperator.GreaterThan, "2024/04/01", "", false)]
    public void 抽出条件(FilterOperator op, string value, string? input, bool expected)
    {
        var def = Def(new OutputField { Name = "a", Source = "CD" });
        def.Filters.Add(new FilterCondition { Column = "CD", Operator = op, Value = value });
        var conv = new RowConverter(def, Cols);
        Assert.Equal(expected, conv.Accept([input, null, null, null, null, null, null]));
    }

    [Fact]
    public void 定義はJSONで往復できる()
    {
        var def = Core.Samples.SampleMappings.Customers("stg.顧客", OutputFormat.Dataverse);
        var json = MappingRepository.ToJson(def);
        Assert.Contains("\"Format\": \"Dataverse\"", json);
        Assert.Contains("顧客コード", json);
        var back = MappingRepository.FromJson(json);
        Assert.Equal(def.Fields.Count, back.Fields.Count);
        Assert.Equal(TransformKind.CodeMap, back.Fields[6].Transforms[0].Kind);
        Assert.Equal(json, MappingRepository.ToJson(back));
    }
}

public class MappingFactoryTests
{
    [Fact]
    public void 解析結果から項目と型と入力書式を作る()
    {
        var p = AnalysisService.Profile(["CD", "登録日", "金額", "ｶﾅ"],
            [["001", "20240401", "1,000", " ﾔﾏﾀﾞ"], ["002", "20240402", "2,000", "ｻﾄｳ"], ["003", "20240403", "5", "ｽｽﾞｷ"]], "stg.顧客");
        var def = MappingFactory.FromProfile(p);
        Assert.Equal("stg.顧客", def.SourceTable);
        Assert.Equal(FieldType.Text, def.Fields[0].Type);
        Assert.True(def.Fields[0].Required);
        Assert.Equal(FieldType.Date, def.Fields[1].Type);
        Assert.Equal("yyyyMMdd", def.Fields[1].InputFormat);
        Assert.Equal(FieldType.Integer, def.Fields[2].Type);
        Assert.Contains(def.Fields[3].Transforms, t => t.Kind == TransformKind.Trim);
        Assert.Contains(def.Fields[3].Transforms, t => t.Kind == TransformKind.HalfKanaToFull);
    }

    [Fact]
    public void 内部名は英数字で重複しない()
    {
        var fields = new List<OutputField> { new() { Name = "顧客名" }, new() { Name = "Customer Code" }, new() { Name = "customer_code" }, new() { Name = "Title" }, new() { Name = "2nd" } };
        MappingFactory.AssignApiNames(fields);
        Assert.Equal(["field01", "customer_code", "customer_code2", "field04", "f2nd"], fields.Select(f => f.ApiName));
    }

    [Fact]
    public void コード値の列から変換表のひな形()
    {
        var values = Enumerable.Range(0, 60).Select(i => new string?[] { new[] { "02", "01" }[i % 2] }).ToList();
        var p = AnalysisService.Profile(["区分"], values, "t");
        var map = MappingFactory.CodeMapFromColumn(p.Columns[0]);
        Assert.Equal(["01", "02"], map.Entries.Select(e => e.From));
        Assert.Equal("Error", map.Unmatched);
    }
}
