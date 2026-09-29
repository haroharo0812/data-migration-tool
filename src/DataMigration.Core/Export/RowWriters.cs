using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using DataMigration.Core.Mapping;
using DataMigration.Core.Text;

namespace DataMigration.Core.Export;

/// <summary>変換済みの行を1件ずつ書き出す。ファイル分割は呼び出し側が writer を作り直して行う。</summary>
public interface IRowWriter : IDisposable
{
    void Begin();
    void Write(ConvertedRow row);
    void End();
}

public static class RowWriterFactory
{
    public static IRowWriter Create(Stream stream, MappingDefinition def) => def.Output.Format switch
    {
        OutputFormat.Delimited => new DelimitedRowWriter(stream, def),
        OutputFormat.FixedWidth => new FixedWidthRowWriter(stream, def),
        OutputFormat.Json => new JsonRowWriter(stream, def, lines: false),
        OutputFormat.JsonLines => new JsonRowWriter(stream, def, lines: true),
        OutputFormat.Xml => new XmlRowWriter(stream, def),
        OutputFormat.SqlInsert => new SqlInsertRowWriter(stream, def),
        OutputFormat.SharePointList or OutputFormat.Dataverse => new CanonicalCsvWriter(stream, def),
        _ => throw new NotSupportedException($"{def.Output.Format} はファイル出力ではありません。"),
    };

    public static string NewLine(NewLineKind k) => k switch
    {
        NewLineKind.Lf => "\n",
        NewLineKind.Cr => "\r",
        NewLineKind.None => "",
        _ => "\r\n",
    };
}

internal abstract class TextRowWriter : IRowWriter
{
    protected readonly StreamWriter W;
    protected readonly MappingDefinition Def;
    protected readonly string Nl;

    protected TextRowWriter(Stream s, MappingDefinition def, Encoding? encoding = null)
    {
        Def = def;
        W = new StreamWriter(s, encoding ?? TextEncodings.GetForOutput(def.Output.Encoding), 1 << 16, leaveOpen: false);
        Nl = RowWriterFactory.NewLine(def.Output.NewLine);
    }

    public virtual void Begin() { }
    public abstract void Write(ConvertedRow row);

    public virtual void End()
    {
        if (Def.Output.AppendEof) W.Write('\x1A');
        W.Flush();
    }

    public void Dispose() => W.Dispose();
}

/// <summary>CSV/TSV など。囲み方は QuoteMode で選ぶ。</summary>
internal sealed class DelimitedRowWriter : TextRowWriter
{
    private readonly string _delim;
    private readonly string _quote;

    public DelimitedRowWriter(Stream s, MappingDefinition def) : base(s, def)
    {
        _delim = def.Output.Delimiter is "\\t" or "TAB" or "タブ" ? "\t" : def.Output.Delimiter;
        if (_delim.Length == 0) _delim = ",";
        _quote = def.Output.Quote;
    }

    public override void Begin()
    {
        if (!Def.Output.Header) return;
        W.Write(string.Join(_delim, Def.Fields.Select(f => Escape(f.Name, true))));
        W.Write(Nl.Length == 0 ? "\r\n" : Nl);
    }

    public override void Write(ConvertedRow row)
    {
        for (int i = 0; i < row.Text.Length; i++)
        {
            if (i > 0) W.Write(_delim);
            var v = row.Text[i];
            if (v == null) { W.Write(Def.Output.NullText); continue; }
            W.Write(Escape(v, Def.Fields[i].Type == FieldType.Text));
        }
        W.Write(Nl.Length == 0 ? "\r\n" : Nl);
    }

    internal string Escape(string v, bool isText)
    {
        if (_quote.Length == 0) return v;
        bool quote = Def.Output.QuoteMode switch
        {
            QuoteMode.Always => true,
            QuoteMode.TextOnly => isText || NeedsQuote(v),
            QuoteMode.Never => false,
            _ => NeedsQuote(v),
        };
        return quote ? _quote + v.Replace(_quote, _quote + _quote) + _quote : v;
    }

    private bool NeedsQuote(string v) =>
        v.Contains(_delim, StringComparison.Ordinal) || v.Contains(_quote, StringComparison.Ordinal) || v.Contains('\n') || v.Contains('\r')
        || (v.Length > 0 && (v[0] == ' ' || v[^1] == ' '));
}

/// <summary>固定長。項目の長さはバイト数（出力文字コードで数える）。</summary>
internal sealed class FixedWidthRowWriter : TextRowWriter
{
    private readonly Encoding _enc;

    public FixedWidthRowWriter(Stream s, MappingDefinition def) : base(s, def)
    {
        _enc = TextEncodings.Get(def.Output.Encoding == TextEncodings.Utf8Bom ? TextEncodings.Utf8 : def.Output.Encoding);
        var bad = def.Fields.Where(f => f.Length <= 0).Select(f => f.Name).ToList();
        if (bad.Count > 0) throw new InvalidOperationException($"固定長では全項目に長さ（バイト数）が必要です: {string.Join(", ", bad)}");
    }

    public override void Begin()
    {
        if (!Def.Output.Header) return;
        var sb = new StringBuilder();
        foreach (var f in Def.Fields) sb.Append(Pad(RowConverter.TruncateBytes(f.Name, f.Length, _enc), f.Length, Align.Left, " "));
        W.Write(sb.ToString());
        W.Write(Nl);
    }

    public override void Write(ConvertedRow row)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < row.Text.Length; i++)
        {
            var f = Def.Fields[i];
            var v = row.Text[i] ?? Def.Output.NullText;
            v = RowConverter.TruncateBytes(v, f.Length, _enc);
            sb.Append(Pad(v, f.Length, f.Align, f.PadChar));
        }
        W.Write(sb.ToString());
        W.Write(Nl);
    }

    /// <summary>バイト数で埋める。全角の埋め文字（　）は2バイトとして数える。</summary>
    internal string Pad(string v, int bytes, Align align, string padChar)
    {
        var pad = string.IsNullOrEmpty(padChar) ? " " : padChar[..1];
        int padBytes = Math.Max(1, _enc.GetByteCount(pad));
        int remain = bytes - _enc.GetByteCount(v);
        var sb = new StringBuilder();
        while (remain >= padBytes) { sb.Append(pad); remain -= padBytes; }
        // 全角で割り切れない端数は半角スペースで埋める
        while (remain > 0) { sb.Append(' '); remain--; }
        return align == Align.Right ? sb + v : v + sb;
    }
}

/// <summary>JSON 配列または JSON Lines。数値・真偽は JSON の型で書く。</summary>
internal sealed class JsonRowWriter : IRowWriter
{
    private readonly Stream _s;
    private readonly MappingDefinition _def;
    private readonly bool _lines;
    private readonly Utf8JsonWriter _w;
    private readonly byte[] _nl;

    public JsonRowWriter(Stream s, MappingDefinition def, bool lines)
    {
        _s = s;
        _def = def;
        _lines = lines;
        // JSON は UTF-8 固定（RFC 8259）
        _w = new Utf8JsonWriter(s, new JsonWriterOptions
        {
            Indented = !lines && def.Output.JsonIndented,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            SkipValidation = lines,
        });
        _nl = Encoding.UTF8.GetBytes(def.Output.NewLine == NewLineKind.CrLf ? "\r\n" : "\n");
    }

    public void Begin()
    {
        if (!_lines) _w.WriteStartArray();
    }

    public void Write(ConvertedRow row)
    {
        _w.WriteStartObject();
        for (int i = 0; i < row.Text.Length; i++)
        {
            var f = _def.Fields[i];
            _w.WritePropertyName(f.Name);
            WriteValue(_w, f, row.Text[i], row.Typed[i]);
        }
        _w.WriteEndObject();
        if (_lines)
        {
            _w.Flush();
            _s.Write(_nl);
            _w.Reset(_s);
        }
    }

    internal static void WriteValue(Utf8JsonWriter w, OutputField f, string? text, object? typed)
    {
        if (text == null) { w.WriteNullValue(); return; }
        // 書式を指定した数値（例: 00012）は文字列として書かないと意味が変わる
        bool formatted = !string.IsNullOrEmpty(f.Format);
        switch (typed)
        {
            case long l when !formatted: w.WriteNumberValue(l); break;
            case decimal d when !formatted: w.WriteNumberValue(d); break;
            // 真偽は書式が既定（1|0・true|false）なら JSON の true/false、それ以外（"はい|いいえ" など）は文字列
            case bool b when !formatted || f.Format is "1|0" or "true|false": w.WriteBooleanValue(b); break;
            default: w.WriteStringValue(text); break;
        }
    }

    public void End()
    {
        if (!_lines) _w.WriteEndArray();
        _w.Flush();
    }

    public void Dispose()
    {
        _w.Dispose();
        _s.Dispose();
    }
}

/// <summary>XML。項目名は XML 名として使える形にエンコードする。</summary>
internal sealed class XmlRowWriter : IRowWriter
{
    private readonly XmlWriter _w;
    private readonly MappingDefinition _def;
    private readonly string[] _names;

    public XmlRowWriter(Stream s, MappingDefinition def)
    {
        _def = def;
        _w = XmlWriter.Create(s, new XmlWriterSettings
        {
            Encoding = TextEncodings.GetForOutput(def.Output.Encoding),
            Indent = true,
            NewLineChars = RowWriterFactory.NewLine(def.Output.NewLine == NewLineKind.None ? NewLineKind.CrLf : def.Output.NewLine),
        });
        _names = def.Fields.Select(f => XmlConvert.EncodeLocalName(string.IsNullOrWhiteSpace(f.Name) ? "field" : f.Name)!).ToArray();
    }

    public void Begin()
    {
        _w.WriteStartDocument();
        _w.WriteStartElement(XmlConvert.EncodeLocalName(_def.Output.XmlRootName.Length == 0 ? "Rows" : _def.Output.XmlRootName));
    }

    public void Write(ConvertedRow row)
    {
        _w.WriteStartElement(XmlConvert.EncodeLocalName(_def.Output.XmlRowName.Length == 0 ? "Row" : _def.Output.XmlRowName));
        for (int i = 0; i < row.Text.Length; i++)
        {
            _w.WriteStartElement(_names[i]);
            if (row.Text[i] == null) _w.WriteAttributeString("xsi", "nil", "http://www.w3.org/2001/XMLSchema-instance", "true");
            else _w.WriteString(RemoveInvalidXmlChars(row.Text[i]!));
            _w.WriteEndElement();
        }
        _w.WriteEndElement();
    }

    private static string RemoveInvalidXmlChars(string s) =>
        s.Any(c => !XmlConvert.IsXmlChar(c) && !char.IsSurrogate(c)) ? new string(s.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)).ToArray()) : s;

    public void End()
    {
        _w.WriteEndElement();
        _w.WriteEndDocument();
        _w.Flush();
    }

    public void Dispose() => _w.Dispose();
}

/// <summary>SQL Server 向け INSERT 文（必要なら CREATE TABLE 付き）。</summary>
internal sealed class SqlInsertRowWriter : TextRowWriter
{
    private readonly string _table;
    private int _inBatch;

    public SqlInsertRowWriter(Stream s, MappingDefinition def) : base(s, def)
    {
        var t = string.IsNullOrWhiteSpace(def.Output.TargetTable) ? def.Name : def.Output.TargetTable;
        _table = ColumnNames.QuoteTable(t, "dbo");
    }

    public override void Begin()
    {
        W.Write($"-- 変換定義「{Def.Name}」から出力（{DateTime.Now:yyyy/MM/dd HH:mm:ss}）{Nl}");
        W.Write($"SET NOCOUNT ON;{Nl}");
        if (Def.Output.SqlIncludeCreate)
        {
            W.Write($"IF OBJECT_ID(N'{_table.Replace("'", "''")}') IS NULL{Nl}");
            W.Write(SqlTypes.CreateTableSql(_table, Def.Fields, Nl));
            W.Write($"GO{Nl}");
        }
    }

    public override void Write(ConvertedRow row)
    {
        int per = Math.Clamp(Def.Output.SqlRowsPerInsert, 1, 1000); // SQL Server の VALUES は 1000 行まで
        if (_inBatch == 0)
        {
            W.Write($"INSERT INTO {_table} ({string.Join(", ", Def.Fields.Select(f => ColumnNames.Quote(f.Name)))}) VALUES{Nl}");
        }
        else W.Write($",{Nl}");
        W.Write("(");
        for (int i = 0; i < row.Text.Length; i++)
        {
            if (i > 0) W.Write(", ");
            W.Write(SqlTypes.Literal(Def.Fields[i], row.Text[i], row.Typed[i]));
        }
        W.Write(")");
        _inBatch++;
        if (_inBatch >= per)
        {
            W.Write($";{Nl}");
            _inBatch = 0;
        }
    }

    public override void End()
    {
        if (_inBatch > 0) W.Write($";{Nl}");
        W.Write($"GO{Nl}");
        base.End();
    }
}

/// <summary>
/// SharePoint / Dataverse 取込スクリプト用の CSV（UTF-8 BOM・ヘッダーは ApiName・値は ISO 形式）。
/// 見た目の書式（和暦や桁区切り）を外し、スクリプト側で型どおりに解釈できる形にそろえる。
/// </summary>
internal sealed class CanonicalCsvWriter : TextRowWriter
{
    public CanonicalCsvWriter(Stream s, MappingDefinition def) : base(s, def, new UTF8Encoding(true)) { }

    public override void Begin()
    {
        W.Write(string.Join(",", Def.Fields.Select(f => Quote(f.ApiName))));
        W.Write("\r\n");
    }

    public override void Write(ConvertedRow row)
    {
        for (int i = 0; i < row.Text.Length; i++)
        {
            if (i > 0) W.Write(',');
            W.Write(Quote(Canonical(Def.Fields[i], row.Text[i], row.Typed[i])));
        }
        W.Write("\r\n");
    }

    public override void End() => W.Flush();

    internal static string Canonical(OutputField f, string? text, object? typed) => typed switch
    {
        null => text == null ? "" : text,
        DateTime d when f.Type == FieldType.Date => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => text ?? "",
    };

    private static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
