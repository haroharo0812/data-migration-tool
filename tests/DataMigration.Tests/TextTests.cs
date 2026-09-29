using System.Text;
using DataMigration.Core.Text;

namespace DataMigration.Tests;

public class TextEncodingsTests
{
    static TextEncodingsTests() => TextEncodings.EnsureRegistered();

    [Fact]
    public void BOM付きUTF8を判定する() =>
        Assert.Equal(TextEncodings.Utf8, TextEncodings.Detect(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("顧客")).ToArray()));

    [Fact]
    public void BOMなしUTF8を判定する() =>
        Assert.Equal(TextEncodings.Utf8, TextEncodings.Detect(Encoding.UTF8.GetBytes("顧客CD,顧客名\n000001,山田\n")));

    [Fact]
    public void ShiftJISを判定する() =>
        Assert.Equal(TextEncodings.ShiftJis, TextEncodings.Detect(TextEncodings.Get(TextEncodings.ShiftJis).GetBytes("顧客CD,顧客名,ｶﾅ\r\n000001,山田商事,ﾔﾏﾀﾞ\r\n")));

    [Fact]
    public void EUCJPを判定する()
    {
        // Shift_JIS として読めない並び（EUC の 0xA1-0xFE 2バイト）を含める
        var bytes = TextEncodings.Get(TextEncodings.EucJp).GetBytes("顧客名称,住所\n東京都千代田区丸の内\n");
        Assert.Equal(TextEncodings.EucJp, TextEncodings.Detect(bytes));
    }

    [Fact]
    public void BOMなしUTF16LEを判定する() =>
        Assert.Equal(TextEncodings.Utf16Le, TextEncodings.Detect(Encoding.Unicode.GetBytes("abc,def\r\n123,456\r\n")));

    [Fact]
    public void ASCIIだけならUTF8() =>
        Assert.Equal(TextEncodings.Utf8, TextEncodings.Detect(Encoding.ASCII.GetBytes("a,b,c\n1,2,3\n")));

    [Fact]
    public void 末尾で切れたUTF8も正しいとみなす()
    {
        var b = Encoding.UTF8.GetBytes("あいう");
        Assert.True(TextEncodings.IsValidUtf8(b.AsSpan(0, b.Length - 1)));
    }

    [Fact]
    public void 出力用UTF8BOMはBOMを付ける() =>
        Assert.Equal(3, TextEncodings.GetForOutput(TextEncodings.Utf8Bom).GetPreamble().Length);
}

public class JapaneseTextTests
{
    [Theory]
    [InlineData("ｶﾞｷﾞｸﾞ", "ガギグ")]
    [InlineData("ﾊﾟﾋﾟﾌﾟ", "パピプ")]
    [InlineData("ｳﾞｧｲｵﾘﾝ", "ヴァイオリン")]
    [InlineData("ｶﾌﾞｼｷｶﾞｲｼｬ", "カブシキガイシャ")]
    [InlineData("ｱｲｳ-123", "アイウ-123")]
    public void 半角カナを全角にする(string input, string expected) => Assert.Equal(expected, JapaneseText.HalfKanaToFull(input));

    [Theory]
    [InlineData("ガギグ", "ｶﾞｷﾞｸﾞ")]
    [InlineData("パン", "ﾊﾟﾝ")]
    [InlineData("ヴ", "ｳﾞ")]
    [InlineData("やまだ", "ﾔﾏﾀﾞ")]
    public void 全角カナを半角にする(string input, string expected) => Assert.Equal(expected, JapaneseText.FullKanaToHalf(input));

    [Fact]
    public void 全角英数を半角にする() => Assert.Equal("03-1234-5678 ABC", JapaneseText.ToHalfWidthAlnum("０３－１２３４－５６７８　ＡＢＣ"));

    [Fact]
    public void 半角英数を全角にする() => Assert.Equal("ＡＢＣ１２３", JapaneseText.ToFullWidthAlnum("ABC123"));

    [Theory]
    [InlineData('①', true)]
    [InlineData('㈱', true)]
    [InlineData('髙', true)]
    [InlineData('あ', false)]
    [InlineData('高', false)]
    [InlineData('A', false)]
    public void 機種依存文字を判定する(char c, bool expected) => Assert.Equal(expected, JapaneseText.IsVendorSpecific(c));

    [Fact]
    public void ShiftJISにない文字を判定する()
    {
        Assert.True(JapaneseText.IsNotInCp932("𠮷野家", 0, out var len));
        Assert.Equal(2, len);
        Assert.True(JapaneseText.IsNotInCp932("😀", 0, out _));
        Assert.False(JapaneseText.IsNotInCp932("吉野家", 0, out _));
    }

    [Fact]
    public void 値の形を作る() => Assert.Equal("999-9999", JapaneseText.Shape("123-4567"));

    [Fact]
    public void 全角記号は全角英数に数えない()
    {
        Assert.False(JapaneseText.IsFullWidthAlnum('（'));
        Assert.True(JapaneseText.IsFullWidthAlnum('Ａ'));
    }
}

public class DateParsingTests
{
    [Theory]
    [InlineData("令和6年4月1日", 2024, 4, 1)]
    [InlineData("R6.4.1", 2024, 4, 1)]
    [InlineData("R06/04/01", 2024, 4, 1)]
    [InlineData("H31-04-30", 2019, 4, 30)]
    [InlineData("平成元年5月1日", 1989, 5, 1)]
    [InlineData("S64.1.7", 1989, 1, 7)]
    [InlineData("昭和45年12月31日", 1970, 12, 31)]
    public void 和暦を読む(string s, int y, int m, int d)
    {
        Assert.True(DateParsing.TryParseWareki(s, out var v));
        Assert.Equal(new DateTime(y, m, d), v);
    }

    [Theory]
    [InlineData("R6.2.30")]
    [InlineData("X6.1.1")]
    [InlineData("2024/01/01")]
    public void 和暦でないか実在しない日付は読まない(string s) => Assert.False(DateParsing.TryParseWareki(s, out _));

    [Fact]
    public void 西暦を和暦にする()
    {
        Assert.Equal("令和6年4月1日", DateParsing.ToWareki(new DateTime(2024, 4, 1)));
        Assert.Equal("令和元年5月1日", DateParsing.ToWareki(new DateTime(2019, 5, 1)));
    }

    [Theory]
    [InlineData("20240401")]
    [InlineData("2024/04/01")]
    [InlineData("2024-4-1")]
    [InlineData("2024年4月1日")]
    [InlineData("令和6年4月1日")]
    public void 自動判定で読む(string s)
    {
        Assert.True(DateParsing.TryParse(s, null, out var d));
        Assert.Equal(new DateTime(2024, 4, 1), d.Date);
    }

    [Fact]
    public void 書式指定があればその書式だけで読む()
    {
        Assert.False(DateParsing.TryParse("2024/04/01", ["yyyyMMdd"], out _));
        Assert.True(DateParsing.TryParse("20240401", ["yyyyMMdd"], out _));
    }

    [Fact]
    public void 範囲外の年は日付とみなさない() => Assert.False(DateParsing.TryParseExact("00000000", "yyyyMMdd", out _));
}

public class ColumnNamesTests
{
    [Fact]
    public void 空と重複と管理列名を直す()
    {
        var names = ColumnNames.MakeUnique(["顧客CD", "", "顧客CD", "_RowNo", " 名前 "]);
        Assert.Equal(["顧客CD", "列2", "顧客CD_2", "_RowNo_src", "名前"], names);
    }

    [Theory]
    [InlineData("顧客", "stg", "顧客")]
    [InlineData("dbo.顧客", "dbo", "顧客")]
    [InlineData("[out].[a.b]", "out", "a.b")]
    [InlineData("[x]]y].t", "x]y", "t")]
    public void テーブル名を分解する(string input, string schema, string table)
    {
        var (s, t) = ColumnNames.SplitTable(input);
        Assert.Equal(schema, s);
        Assert.Equal(table, t);
    }

    [Fact]
    public void 識別子をエスケープする() => Assert.Equal("[a]]b]", ColumnNames.Quote("a]b"));

    [Fact]
    public void ファイル名からテーブル名を作る() => Assert.Equal("旧販売_顧客マスタ", ColumnNames.TableNameFromFile(@"C:\x\旧販売_顧客マスタ.csv"));
}
