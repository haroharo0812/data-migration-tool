using DataMigration.Core.Analysis;

namespace DataMigration.Tests;

public class ColumnProfilerTests
{
    private static ColumnProfile Profile(params string?[] values)
    {
        var p = new ColumnProfiler(1, "c");
        foreach (var v in values) p.Add(v);
        return p.Build();
    }

    [Fact]
    public void 整数を推定する()
    {
        var p = Profile("1", "20", "-3", "400");
        Assert.Equal(InferredKind.Integer, p.Kind);
        Assert.Equal("INT", p.SqlType);
    }

    [Fact]
    public void 大きな整数はBIGINT() => Assert.Equal("BIGINT", Profile("1", "9999999999", "3").SqlType);

    [Fact]
    public void 先頭ゼロのコードは文字列のまま()
    {
        var p = Profile("001", "002", "010");
        Assert.Equal(InferredKind.Text, p.Kind);
        Assert.Equal(3, p.LeadingZeroCount);
        Assert.Contains(p.Notes, n => n.Contains("先頭ゼロ"));
    }

    [Fact]
    public void 電話番号は先頭ゼロの数値扱いにしない() => Assert.Equal(0, Profile("03-1234-5678", "090-1111-2222").LeadingZeroCount);

    [Fact]
    public void 桁区切り付きの金額は整数()
    {
        var p = Profile("1,000", "25,000,000", "300");
        Assert.Equal(InferredKind.Integer, p.Kind);
        Assert.Equal(2, p.ThousandsSeparatorCount);
    }

    [Fact]
    public void カンマの位置がおかしい値は数値にしない() => Assert.Equal(InferredKind.Text, Profile("1,2", "3").Kind);

    [Fact]
    public void 小数の桁を測る()
    {
        var p = Profile("12.5", "1234.25", "-0.125");
        Assert.Equal(InferredKind.Decimal, p.Kind);
        Assert.Equal(3, p.DecimalScale);
        Assert.Equal("DECIMAL(7,3)", p.SqlType);
    }

    [Fact]
    public void yyyyMMddは日付()
    {
        var p = Profile("20240401", "20231231", "20000229");
        Assert.Equal(InferredKind.Date, p.Kind);
        Assert.Equal("yyyyMMdd", p.DateFormat);
    }

    [Fact]
    public void 実在しない日付があれば日付にしない() => Assert.NotEqual(InferredKind.Date, Profile("20240401", "20240230", "20240501").Kind);

    [Fact]
    public void 日時を推定する()
    {
        var p = Profile("2024/04/01 10:00:00", "2024/04/02 23:59:59");
        Assert.Equal(InferredKind.DateTime, p.Kind);
        Assert.Equal("DATETIME2(0)", p.SqlType);
    }

    [Fact]
    public void 和暦の列を日付と推定する()
    {
        var p = Profile("令和6年4月1日", "平成元年5月1日", "昭和50年1月1日");
        Assert.Equal(InferredKind.Date, p.Kind);
        Assert.Equal("和暦", p.DateFormat);
    }

    [Fact]
    public void ゼロ埋めの違いだけの書式は混在と言わない()
    {
        var p = Profile("2024/04/01", "2024/12/31", "2023/10/10");
        Assert.DoesNotContain(p.Notes, n => n.Contains("複数の日付書式"));
    }

    [Fact]
    public void 真偽を推定する() => Assert.Equal(InferredKind.Boolean, Profile("0", "1", "1", "0").Kind);

    [Fact]
    public void 全件空()
    {
        var p = Profile(null, "", null);
        Assert.Equal(InferredKind.Empty, p.Kind);
        Assert.Equal(1.0, p.NullRate);
    }

    [Fact]
    public void 一意で空が無ければキー候補()
    {
        Assert.True(Profile("A", "B", "C").IsKeyCandidate);
        Assert.False(Profile("A", "B", "B").IsKeyCandidate);
        Assert.False(Profile("A", null, "C").IsKeyCandidate);
    }

    [Fact]
    public void 種類が少なければコード値候補()
    {
        var values = Enumerable.Range(0, 100).Select(i => new[] { "01", "02", "03" }[i % 3]).ToArray();
        var p = Profile(values);
        Assert.True(p.LooksLikeCode);
        Assert.Equal(3, p.TopValues.Count);
        Assert.Equal(34, p.TopValues[0].Count);
    }

    [Fact]
    public void 小さい整数が多いだけではコード値にしない()
    {
        var values = Enumerable.Range(0, 200).Select(i => (i % 40 + 1).ToString()).ToArray();
        Assert.False(Profile(values).LooksLikeCode);
    }

    [Fact]
    public void 文字の問題を数える()
    {
        var p = Profile(" 前空白", "①番", "ｶﾅ", "ＡＢＣ", "𠮷田", "改\n行");
        Assert.Equal(1, p.WhitespaceEdgeCount);
        Assert.Equal(1, p.VendorCharCount);
        Assert.Equal(1, p.HalfWidthKanaCount);
        Assert.Equal(1, p.FullWidthAlnumCount);
        Assert.Equal(1, p.NotSjisCount);
        Assert.Equal(1, p.NewLineCount);
        Assert.Contains(p.Notes, n => n.Contains("Shift_JIS に変換できない"));
    }

    [Fact]
    public void バイト数を測る()
    {
        var p = Profile("あいう", "ab");
        Assert.Equal(6, p.MaxBytesSjis);
        Assert.Equal(9, p.MaxBytesUtf8);
        Assert.Equal(3, p.MaxLength);
        Assert.Equal(2, p.MinLength);
    }

    [Fact]
    public void 固定長の文字列はNCHAR() => Assert.Equal("NCHAR(4)", Profile("AB01", "AB02", "CD03").SqlType);

    [Fact]
    public void 長い文字列はNVARCHARを10単位で切り上げ() => Assert.Equal("NVARCHAR(30)", Profile(new string('x', 23), "y").SqlType);

    [Fact]
    public void SharePointとDataverseの上限を注意する()
    {
        Assert.Contains(Profile(new string('x', 300), "a").Notes, n => n.Contains("SharePoint"));
        Assert.Contains(Profile(new string('x', 4100), "a").Notes, n => n.Contains("Dataverse"));
    }
}

public class AnalysisServiceTests
{
    [Fact]
    public void 表全体の解析とDDL案()
    {
        var rows = new[]
        {
            new string?[] { "001", "山田", "20240401", "1,000" },
            new string?[] { "002", "佐藤", "20240402", "2,500" },
            new string?[] { "003", null, "20240403", "300" },
        };
        var p = AnalysisService.Profile(["CD", "名前", "登録日", "金額"], rows, "stg.顧客");
        Assert.Equal(3, p.RowCount);
        Assert.Equal(["CD", "金額"], p.KeyCandidates);
        Assert.Contains("[CD] NCHAR(3) NOT NULL", p.SuggestedDdl);
        Assert.Contains("[登録日] DATE NOT NULL", p.SuggestedDdl);
        Assert.Contains("[名前] NCHAR(2) NULL", p.SuggestedDdl); // 全件2文字なので固定長
        Assert.Contains("PRIMARY KEY ([CD])", p.SuggestedDdl);
        Assert.Contains(p.Findings, f => f.Contains("先頭ゼロ"));
    }

    [Fact]
    public void 解析結果をCSVに出す()
    {
        using var t = new TempDir();
        var p = AnalysisService.Profile(["a"], [["1"], ["2"]], "x");
        var path = Path.Combine(t.Path, "r.csv");
        AnalysisService.ExportCsv(p, path);
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("整数", lines[1]);
    }
}
