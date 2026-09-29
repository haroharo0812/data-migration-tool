namespace DataMigration.Core.Import;

public enum SourceFormat
{
    /// <summary>CSV・TSV など区切り文字で分けたテキスト。</summary>
    Delimited,
    /// <summary>固定長（バイト位置で項目を切り出す）。汎用機・旧基幹の出力に多い。</summary>
    FixedWidth,
}

/// <summary>固定長ファイルの1項目の定義（開始位置は1始まりのバイト位置）。</summary>
public sealed class FixedFieldDef
{
    public string Name { get; set; } = "";
    public int Start { get; set; } = 1;
    public int Length { get; set; } = 1;
}

/// <summary>読み込むファイルの形式。取込履歴にもそのまま JSON で残す。</summary>
public sealed class SourceOptions
{
    public SourceFormat Format { get; set; } = SourceFormat.Delimited;
    /// <summary>TextEncodings の表示名。「自動判定」なら先頭64KBから判定する。</summary>
    public string Encoding { get; set; } = Text.TextEncodings.Auto;
    public string Delimiter { get; set; } = ",";
    /// <summary>囲み文字。空なら囲みなし。</summary>
    public string Quote { get; set; } = "\"";
    public bool HasHeader { get; set; } = true;
    /// <summary>先頭から読み飛ばす行数（ヘッダーより前の表題行など）。</summary>
    public int SkipLines { get; set; }
    public bool TrimValues { get; set; }
    public bool EmptyAsNull { get; set; } = true;
    /// <summary>固定長で改行が無い場合の1レコードのバイト数（0なら改行区切り）。</summary>
    public int RecordLength { get; set; }
    public List<FixedFieldDef> FixedFields { get; set; } = [];

    public char DelimiterChar => Delimiter switch
    {
        "\\t" or "TAB" or "タブ" => '\t',
        { Length: > 0 } d => d[0],
        _ => ',',
    };

    public char? QuoteChar => string.IsNullOrEmpty(Quote) ? null : Quote[0];

    public SourceOptions Clone() => new()
    {
        Format = Format,
        Encoding = Encoding,
        Delimiter = Delimiter,
        Quote = Quote,
        HasHeader = HasHeader,
        SkipLines = SkipLines,
        TrimValues = TrimValues,
        EmptyAsNull = EmptyAsNull,
        RecordLength = RecordLength,
        FixedFields = FixedFields.Select(f => new FixedFieldDef { Name = f.Name, Start = f.Start, Length = f.Length }).ToList(),
    };

    /// <summary>拡張子から区切り文字の初期値を決める。</summary>
    public static SourceOptions ForFile(string path)
    {
        var o = new SourceOptions();
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".tsv" or ".tab") o.Delimiter = "\t";
        else if (ext is ".dat" or ".txt")
        {
            // 中身を見てタブ/パイプ/カンマのどれが多いかで決める
            try
            {
                using var sr = new StreamReader(path, Text.TextEncodings.Get(Text.TextEncodings.Detect(path)));
                var line = sr.ReadLine() ?? "";
                var counts = new[] { (',', line.Count(c => c == ',')), ('\t', line.Count(c => c == '\t')), ('|', line.Count(c => c == '|')) };
                var best = counts.OrderByDescending(c => c.Item2).First();
                if (best.Item2 > 0) o.Delimiter = best.Item1.ToString();
            }
            catch (IOException)
            {
            }
        }
        return o;
    }
}
