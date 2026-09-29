using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DataMigration.Core.Export;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;

namespace DataMigration.Tests;

public class WriterTests
{
    static WriterTests() => TextEncodings.EnsureRegistered();

    private static readonly string[] Cols = ["CD", "名前", "金額", "日付"];

    private static MappingDefinition Def(OutputFormat format) => new()
    {
        Name = "t",
        Fields =
        [
            new() { Name = "CD", Source = "CD" },
            new() { Name = "名前", Source = "名前" },
            new() { Name = "金額", Source = "金額", Type = FieldType.Integer },
            new() { Name = "日付", Source = "日付", Type = FieldType.Date, Format = "yyyy/MM/dd" },
        ],
        Output = new OutputSettings { Format = format, Encoding = TextEncodings.Utf8 },
    };

    private static byte[] Write(MappingDefinition def, params string?[][] rows)
    {
        var conv = new RowConverter(def, Cols);
        var ms = new MemoryStream();
        using (var w = RowWriterFactory.Create(new NonClosingStream(ms), def))
        {
            w.Begin();
            long n = 0;
            foreach (var r in rows) w.Write(conv.Convert(r, ++n));
            w.End();
        }
        return ms.ToArray();
    }

    private static string Text(MappingDefinition def, params string?[][] rows) =>
        TextEncodings.Get(def.Output.Encoding == TextEncodings.Utf8Bom ? TextEncodings.Utf8 : def.Output.Encoding).GetString(Write(def, rows)).TrimStart('﻿');

    [Fact]
    public void CSVは必要な項目だけ囲む()
    {
        var s = Text(Def(OutputFormat.Delimited), ["001", "山田,太郎", "1000", "20240401"], ["002", "say \"hi\"", null, null]);
        Assert.Equal("CD,名前,金額,日付\r\n001,\"山田,太郎\",1000,2024/04/01\r\n002,\"say \"\"hi\"\"\",,\r\n", s);
    }

    [Fact]
    public void CSVの囲み方()
    {
        var d = Def(OutputFormat.Delimited);
        d.Output.QuoteMode = QuoteMode.TextOnly;
        d.Output.Header = false;
        d.Output.NewLine = NewLineKind.Lf;
        Assert.Equal("\"001\",\"山田\",1000,2024/04/01\n", Text(d, ["001", "山田", "1000", "20240401"]));
        d.Output.QuoteMode = QuoteMode.Always;
        Assert.Equal("\"001\",\"山田\",\"1000\",\"2024/04/01\"\n", Text(d, ["001", "山田", "1000", "20240401"]));
    }

    [Fact]
    public void TSVとNULL表記()
    {
        var d = Def(OutputFormat.Delimited);
        d.Output.Delimiter = "\\t";
        d.Output.NullText = "\\N";
        d.Output.Header = false;
        Assert.Equal("001\t\\N\t\\N\t\\N\r\n", Text(d, ["001", null, null, null]));
    }

    [Fact]
    public void ShiftJISで書く()
    {
        var d = Def(OutputFormat.Delimited);
        d.Output.Encoding = TextEncodings.ShiftJis;
        d.Output.Header = false;
        var bytes = Write(d, ["001", "山田", "1", "20240401"]);
        Assert.Equal(TextEncodings.Get(TextEncodings.ShiftJis).GetBytes("001,山田,1,2024/04/01\r\n"), bytes);
    }

    [Fact]
    public void BOM付きUTF8()
    {
        var d = Def(OutputFormat.Delimited);
        d.Output.Encoding = TextEncodings.Utf8Bom;
        Assert.Equal([0xEF, 0xBB, 0xBF], Write(d, ["1", "a", "1", "20240101"])[..3]);
    }

    [Fact]
    public void 固定長はバイト数で埋める()
    {
        var d = Def(OutputFormat.FixedWidth);
        d.Output.Encoding = TextEncodings.ShiftJis;
        d.Output.Header = false;
        d.Fields[0].Length = 4;
        d.Fields[1].Length = 7;
        d.Fields[2].Length = 6; d.Fields[2].Align = Align.Right; d.Fields[2].PadChar = "0";
        d.Fields[3].Length = 10;
        var bytes = Write(d, ["01", "山田", "123", "20240401"]);
        var sjis = TextEncodings.Get(TextEncodings.ShiftJis);
        Assert.Equal(sjis.GetBytes("01  山田   0001232024/04/01\r\n"), bytes);
        Assert.Equal(4 + 7 + 6 + 10 + 2, bytes.Length);
    }

    [Fact]
    public void 固定長の全角埋めで端数は半角スペース()
    {
        var d = Def(OutputFormat.FixedWidth);
        d.Output.Encoding = TextEncodings.ShiftJis;
        d.Output.Header = false;
        d.Output.NewLine = NewLineKind.None;
        foreach (var f in d.Fields) f.Length = 5;
        d.Fields[1].PadChar = "　";
        var s = TextEncodings.Get(TextEncodings.ShiftJis).GetString(Write(d, ["1", "山", "1", null]));
        Assert.Equal("1    山　 1         ", s);
    }

    [Fact]
    public void 固定長で長さ未設定はエラー()
    {
        var d = Def(OutputFormat.FixedWidth);
        Assert.Throws<InvalidOperationException>(() => Write(d, ["1", "a", "1", null]));
    }

    [Fact]
    public void JSONは数値を数値で書く()
    {
        var s = Text(Def(OutputFormat.Json), ["001", "山田", "1000", "20240401"], ["002", null, null, null]);
        using var doc = JsonDocument.Parse(s);
        var first = doc.RootElement[0];
        Assert.Equal(JsonValueKind.String, first.GetProperty("CD").ValueKind);
        Assert.Equal(1000, first.GetProperty("金額").GetInt64());
        Assert.Equal("2024/04/01", first.GetProperty("日付").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("名前").ValueKind);
        Assert.Contains("山田", s); // 日本語をエスケープしない
    }

    [Fact]
    public void JSONLinesは1行1件()
    {
        var s = Text(Def(OutputFormat.JsonLines), ["1", "a", "1", null], ["2", "b", "2", null]);
        var lines = s.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("b", JsonDocument.Parse(lines[1]).RootElement.GetProperty("名前").GetString());
    }

    [Fact]
    public void XMLは空をnilにする()
    {
        var s = Text(Def(OutputFormat.Xml), ["001", null, "5", "20240401"]);
        var x = XDocument.Parse(s);
        var row = x.Root!.Elements("Row").Single();
        Assert.Equal("001", row.Element("CD")!.Value);
        Assert.Equal("true", row.Element("名前")!.Attribute(XName.Get("nil", "http://www.w3.org/2001/XMLSchema-instance"))!.Value);
    }

    [Fact]
    public void SQL_INSERTは型に合ったリテラルを書く()
    {
        var d = Def(OutputFormat.SqlInsert);
        d.Output.TargetTable = "dbo.顧客";
        d.Output.SqlRowsPerInsert = 2;
        var s = Text(d, ["001", "O'Brien", "10", "20240401"], ["002", null, null, null], ["003", "c", "3", null]);
        Assert.Contains("CREATE TABLE [dbo].[顧客]", s);
        Assert.Contains("(N'001', N'O''Brien', 10, '2024-04-01')", s);
        Assert.Contains("(N'002', NULL, NULL, NULL);", s);
        Assert.Equal(2, s.Split("INSERT INTO").Length - 1);
    }

    [Fact]
    public void PowerPlatform用CSVはISO書式で内部名ヘッダー()
    {
        var d = Def(OutputFormat.Dataverse);
        MappingFactory.AssignApiNames(d.Fields);
        var s = Text(d, ["001", "山田", "1000", "20240401"]);
        var lines = s.Split("\r\n");
        Assert.Equal("\"cd\",\"field02\",\"field03\",\"field04\"", lines[0]);
        Assert.Equal("\"001\",\"山田\",\"1000\",\"2024-04-01\"", lines[1]);
    }

    [Fact]
    public void ファイル名のひな形()
    {
        var def = new MappingDefinition { Name = "顧客" };
        var s = ExportService.ExpandName("{name}_{yyyyMMdd}.csv", def, 2);
        Assert.Matches(@"^顧客_\d{8}_002\.csv$", s);
        Assert.Equal("a_b", ExportService.ExpandName("a/b", def, 0));
    }

    [Fact]
    public void 出力のSELECTは並び順と取込順()
    {
        var def = new MappingDefinition { SourceTable = "stg.顧客", OrderBy = ["-登録日", "無い列"] };
        var sql = ExportService.BuildSelect(def, ["CD", "登録日"], 10);
        Assert.StartsWith("SELECT TOP (10) ", sql);
        Assert.EndsWith("ORDER BY [登録日] DESC, [_RowNo]", sql);
    }

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}
