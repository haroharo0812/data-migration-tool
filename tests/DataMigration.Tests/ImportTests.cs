using System.Security.Cryptography;
using System.Text;
using DataMigration.Core.Import;
using DataMigration.Core.Text;

namespace DataMigration.Tests;

public class DelimitedParserTests
{
    private static List<string[]> Parse(string text, char delim = ',', char? quote = '"')
    {
        var p = new DelimitedParser(new StringReader(text), delim, quote);
        var list = new List<string[]>();
        while (p.ReadRecord() is { } r) list.Add(r);
        return list;
    }

    [Fact]
    public void 基本の区切り() => Assert.Equal([["a", "b", "c"], ["1", "2", "3"]], Parse("a,b,c\r\n1,2,3\r\n"));

    [Fact]
    public void 囲み内の区切りと改行と二重引用符()
    {
        var r = Parse("\"a,1\",\"b\r\nc\",\"say \"\"hi\"\"\"\n");
        Assert.Single(r);
        Assert.Equal(["a,1", "b\r\nc", "say \"hi\""], r[0]);
    }

    [Fact]
    public void 改行コードの混在() => Assert.Equal(3, Parse("a\rb\nc\r\n").Count);

    [Fact]
    public void 空行は読み飛ばす() => Assert.Equal(2, Parse("a,b\n\n\r\n1,2\n").Count);

    [Fact]
    public void 末尾の空項目を保持する() => Assert.Equal(["a", "", ""], Parse("a,,\n")[0]);

    [Fact]
    public void 最終行に改行が無くても読む() => Assert.Equal(["x", "y"], Parse("a,b\nx,y")[1]);

    [Fact]
    public void 囲まれていない項目の途中の引用符は文字として扱う() => Assert.Equal(["12\"3", "b"], Parse("12\"3,b\n")[0]);

    [Fact]
    public void 空の囲み項目は空文字() => Assert.Equal(["", "b"], Parse("\"\",b\n")[0]);

    [Fact]
    public void タブ区切りで囲みなし() => Assert.Equal(["a\"b", "c"], Parse("a\"b\tc\n", '\t', null)[0]);

    [Fact]
    public void 閉じない囲みを検出する()
    {
        var p = new DelimitedParser(new StringReader("a,\"bcd\n"), ',', '"');
        var r = p.ReadRecord();
        Assert.NotNull(r);
        Assert.True(p.LastRecordUnterminatedQuote);
    }

    [Fact]
    public void レコードの開始行番号を数える()
    {
        var p = new DelimitedParser(new StringReader("h1,h2\n\"x\ny\",1\nz,2\n"), ',', '"');
        p.ReadRecord();
        Assert.Equal(1, p.RecordStartLine);
        p.ReadRecord();
        Assert.Equal(2, p.RecordStartLine);
        p.ReadRecord();
        Assert.Equal(4, p.RecordStartLine);
    }

    [Fact]
    public void バッファ境界をまたぐ長い項目()
    {
        var longValue = new string('あ', 200_000);
        var r = Parse($"\"{longValue}\",x\n");
        Assert.Equal(longValue, r[0][0]);
        Assert.Equal("x", r[0][1]);
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dmtest_" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name, string content, Encoding? enc = null)
    {
        var p = System.IO.Path.Combine(Path, name);
        System.IO.File.WriteAllText(p, content, enc ?? new UTF8Encoding(false));
        return p;
    }
    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}

public class RecordSourceTests
{
    static RecordSourceTests() => TextEncodings.EnsureRegistered();

    [Fact]
    public void ヘッダーから列名を取り空をNULLにする()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "顧客CD,名前,備考\n001,山田,\n002,,x\n");
        using var src = RecordSource.Open(p, new SourceOptions());
        Assert.Equal(["顧客CD", "名前", "備考"], src.ColumnNames);
        Assert.True(src.Read());
        Assert.Equal(["001", "山田", null], src.Current);
        Assert.True(src.Read());
        Assert.Null(src.Current[1]);
        Assert.False(src.Read());
    }

    [Fact]
    public void ヘッダーなしは列1から()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "1,2\n3,4\n");
        using var src = RecordSource.Open(p, new SourceOptions { HasHeader = false });
        Assert.Equal(["列1", "列2"], src.ColumnNames);
        int n = 0;
        while (src.Read()) n++;
        Assert.Equal(2, n);
    }

    [Fact]
    public void 表題行を読み飛ばす()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "顧客一覧 2024年度\n出力日 2024/04/01\nCD,名前\n1,a\n");
        using var src = RecordSource.Open(p, new SourceOptions { SkipLines = 2 });
        Assert.Equal(["CD", "名前"], src.ColumnNames);
        Assert.True(src.Read());
        Assert.Equal(4, src.LineNumber);
    }

    [Fact]
    public void 列数の過不足を問題として返す()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "a,b,c\n1,2\n1,2,3,4\n1,2,3\n");
        using var src = RecordSource.Open(p, new SourceOptions());
        src.Read();
        Assert.Contains("列数不足", src.Issue);
        Assert.Equal(["1", "2", null], src.Current);
        src.Read();
        Assert.Contains("列数超過", src.Issue);
        Assert.Equal(["1", "2", "3"], src.Current);
        src.Read();
        Assert.Null(src.Issue);
    }

    [Fact]
    public void 読み終えるとファイルのSHA256が分かる()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "a,b\n1,2\n");
        using var src = RecordSource.Open(p, new SourceOptions());
        while (src.Read()) { }
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p))), src.Sha256);
    }

    [Fact]
    public void ShiftJISの固定長をバイト位置で切る()
    {
        using var t = new TempDir();
        var sjis = TextEncodings.Get(TextEncodings.ShiftJis);
        var p = System.IO.Path.Combine(t.Path, "a.dat");
        // 商品CD(4) 商品名(10バイト=全角5文字) 単価(5)
        File.WriteAllBytes(p, sjis.GetBytes("P001ボールペン00120\r\nP002ﾉｰﾄ       00080\r\n"));
        var o = new SourceOptions
        {
            Format = SourceFormat.FixedWidth,
            Encoding = TextEncodings.ShiftJis,
            HasHeader = false,
            FixedFields = [new() { Name = "CD", Start = 1, Length = 4 }, new() { Name = "名", Start = 5, Length = 10 }, new() { Name = "単価", Start = 15, Length = 5 }],
        };
        using var src = RecordSource.Open(p, o);
        src.Read();
        Assert.Equal(["P001", "ボールペン", "00120"], src.Current);
        src.Read();
        Assert.Equal(["P002", "ﾉｰﾄ", "00080"], src.Current);
        Assert.False(src.Read());
    }

    [Fact]
    public void 改行なしの固定長レコード()
    {
        using var t = new TempDir();
        var p = t.File("a.dat", "AAA111BBB222CCC333", Encoding.ASCII);
        var o = new SourceOptions
        {
            Format = SourceFormat.FixedWidth,
            Encoding = TextEncodings.Utf8,
            HasHeader = false,
            RecordLength = 6,
            FixedFields = [new() { Name = "a", Start = 1, Length = 3 }, new() { Name = "b", Start = 4, Length = 3 }],
        };
        using var src = RecordSource.Open(p, o);
        var rows = new List<string?[]>();
        while (src.Read()) rows.Add(src.Current);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["CCC", "333"], rows[2]);
    }

    [Fact]
    public void 固定長のレコード長不足を問題にする()
    {
        using var t = new TempDir();
        var p = t.File("a.dat", "AAA111\nBB\n", Encoding.ASCII);
        var o = new SourceOptions
        {
            Format = SourceFormat.FixedWidth,
            Encoding = TextEncodings.Utf8,
            HasHeader = false,
            FixedFields = [new() { Name = "a", Start = 1, Length = 3 }, new() { Name = "b", Start = 4, Length = 3 }],
        };
        using var src = RecordSource.Open(p, o);
        src.Read();
        Assert.Null(src.Issue);
        src.Read();
        Assert.Contains("レコード長不足", src.Issue);
        Assert.Equal(["BB", null], src.Current);
    }

    [Fact]
    public void 拡張子とTXTの中身から区切り文字を決める()
    {
        using var t = new TempDir();
        Assert.Equal("\t", SourceOptions.ForFile(t.File("a.tsv", "a\tb\n")).Delimiter);
        Assert.Equal("|", SourceOptions.ForFile(t.File("a.txt", "a|b|c\n")).Delimiter);
    }

    [Fact]
    public void プレビューは先頭N件と文字コードを返す()
    {
        using var t = new TempDir();
        var p = t.File("a.csv", "a,b\n" + string.Join("\n", Enumerable.Range(1, 500).Select(i => $"{i},x")), TextEncodings.Get(TextEncodings.ShiftJis));
        var (cols, rows, enc, _) = RecordSource.Preview(p, new SourceOptions(), 100);
        Assert.Equal(2, cols.Count);
        Assert.Equal(100, rows.Count);
        Assert.Equal(TextEncodings.Utf8, enc); // ASCII だけなので UTF-8 と判定
    }

    [Fact]
    public void 取込テーブルの列幅は最大長で決まる()
    {
        Assert.Equal("NVARCHAR(50)", ImportService.StagingType(0));
        Assert.Equal("NVARCHAR(100)", ImportService.StagingType(51));
        Assert.Equal("NVARCHAR(4000)", ImportService.StagingType(4000));
        Assert.Equal("NVARCHAR(MAX)", ImportService.StagingType(4001));
    }
}
