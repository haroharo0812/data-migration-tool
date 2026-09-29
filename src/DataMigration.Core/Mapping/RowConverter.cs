using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DataMigration.Core.Text;

namespace DataMigration.Core.Mapping;

public sealed record FieldError(string Field, string Reason, string? Value);

/// <summary>1行の変換結果。Text は出力する文字列、Typed は型付きの値（JSON・SQL・Power Platform 用）。</summary>
public sealed class ConvertedRow
{
    public required string?[] Text { get; init; }
    public required object?[] Typed { get; init; }
    public List<FieldError> Errors { get; } = [];
    public bool HasError => Errors.Count > 0;
}

/// <summary>
/// 変換定義を「1行ずつ変換する関数」に組み立てる。
/// 正規表現やコード表は最初に1回だけ作るので、大量行でも速い。
/// </summary>
public sealed class RowConverter
{
    private readonly MappingDefinition _def;
    private readonly Func<string?[], long, string?>[] _sources;
    private readonly Func<string?, (string? Value, string? Error)>[][] _steps;
    private readonly Func<string?[], bool>[] _filters;
    private readonly Encoding _outEncoding;
    private readonly bool _byteLength;
    private readonly DateTime _now = DateTime.Now;

    public IReadOnlyList<OutputField> Fields => _def.Fields;
    public IReadOnlyList<string> SourceColumns { get; }

    public RowConverter(MappingDefinition def, IReadOnlyList<string> sourceColumns)
    {
        _def = def;
        SourceColumns = sourceColumns;
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < sourceColumns.Count; i++) index.TryAdd(sourceColumns[i], i);

        var problems = new List<string>();
        _sources = def.Fields.Select(f => BuildSource(f, index, problems)).ToArray();
        _steps = def.Fields.Select(f => f.Transforms.Select(t => BuildStep(t, def, problems)).ToArray()).ToArray();
        _filters = def.Filters.Where(c => !string.IsNullOrEmpty(c.Column)).Select(c => BuildFilter(c, index, problems)).ToArray();
        if (problems.Count > 0) throw new MappingException(problems);

        _outEncoding = TextEncodings.Get(def.Output.Encoding == TextEncodings.Utf8Bom ? TextEncodings.Utf8 : def.Output.Encoding);
        _byteLength = def.Output.Format == OutputFormat.FixedWidth;
    }

    /// <summary>抽出条件を満たすか（元の値で判定）。</summary>
    public bool Accept(string?[] source)
    {
        foreach (var f in _filters) if (!f(source)) return false;
        return true;
    }

    public ConvertedRow Convert(string?[] source, long rowNumber)
    {
        int n = _def.Fields.Count;
        var row = new ConvertedRow { Text = new string?[n], Typed = new object?[n] };
        for (int i = 0; i < n; i++)
        {
            var f = _def.Fields[i];
            string? v = _sources[i](source, rowNumber);
            string? err = null;
            foreach (var step in _steps[i])
            {
                (v, err) = step(v);
                if (err != null) break;
            }
            if (err == null && string.IsNullOrEmpty(v) && f.DefaultValue.Length > 0) v = f.DefaultValue;

            object? typed = null;
            if (err == null) (v, typed, err) = ApplyType(f, v);
            if (err == null && f.Required && string.IsNullOrEmpty(v)) err = "必須項目が空です";
            if (err == null && f.Length > 0 && !string.IsNullOrEmpty(v))
            {
                int len = _byteLength ? _outEncoding.GetByteCount(v) : new StringInfo(v).LengthInTextElements;
                if (len > f.Length)
                {
                    if (f.Overflow == OverflowAction.Truncate)
                    {
                        v = _byteLength ? TruncateBytes(v, f.Length, _outEncoding) : TruncateChars(v, f.Length);
                        if (typed is string) typed = v;
                    }
                    else err = _byteLength ? $"桁あふれ（{len}バイト／上限{f.Length}バイト）" : $"桁あふれ（{len}文字／上限{f.Length}文字）";
                }
            }
            if (err != null)
            {
                row.Errors.Add(new FieldError(f.Name, err, Cut(v ?? SourceText(source, i))));
                v = null;
                typed = null;
            }
            row.Text[i] = string.IsNullOrEmpty(v) ? null : v;
            row.Typed[i] = row.Text[i] == null ? null : typed;
        }
        return row;
    }

    private string? SourceText(string?[] source, int fieldIndex)
    {
        var f = _def.Fields[fieldIndex];
        return f.SourceKind == SourceKind.Column ? _sources[fieldIndex](source, 0) : null;
    }

    private static string? Cut(string? s) => s == null ? null : s.Length <= 1000 ? s : s[..1000];

    private (string? Text, object? Typed, string? Error) ApplyType(OutputField f, string? v)
    {
        if (string.IsNullOrEmpty(v)) return (null, null, null);
        var inputs = SplitFormats(f.InputFormat);
        switch (f.Type)
        {
            case FieldType.Integer:
            {
                var s = v.Trim().Replace(",", "");
                if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                {
                    if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == Math.Truncate(d) && d >= long.MinValue && d <= long.MaxValue)
                        n = (long)d;
                    else return (v, null, "整数に変換できません");
                }
                return (n.ToString(string.IsNullOrEmpty(f.Format) ? "0" : f.Format, CultureInfo.InvariantCulture), n, null);
            }
            case FieldType.Decimal:
            {
                var s = v.Trim().Replace(",", "");
                if (!decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return (v, null, "数値に変換できません");
                if (f.Scale > 0) d = Math.Round(d, f.Scale, MidpointRounding.AwayFromZero);
                var text = string.IsNullOrEmpty(f.Format) ? d.ToString(CultureInfo.InvariantCulture) : d.ToString(f.Format, CultureInfo.InvariantCulture);
                return (text, d, null);
            }
            case FieldType.Date:
            case FieldType.DateTime:
            {
                if (!DateParsing.TryParse(v, inputs, out var dt)) return (v, null, "日付に変換できません");
                if (f.Type == FieldType.Date) dt = dt.Date;
                var fmt = string.IsNullOrEmpty(f.Format) ? (f.Type == FieldType.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss") : f.Format;
                return (DateParsing.Format(dt, fmt), dt, null);
            }
            case FieldType.Boolean:
            {
                var s = v.Trim();
                bool? b = s.ToLowerInvariant() switch
                {
                    "1" or "true" or "t" or "y" or "yes" or "on" or "○" or "はい" or "有" or "済" => true,
                    "0" or "false" or "f" or "n" or "no" or "off" or "×" or "いいえ" or "無" or "未" or "-" => false,
                    _ => null,
                };
                if (b == null) return (v, null, "真偽値に変換できません");
                var parts = (string.IsNullOrEmpty(f.Format) ? "1|0" : f.Format).Split('|');
                var text = b.Value ? parts[0] : (parts.Length > 1 ? parts[1] : "");
                return (text, b.Value, null);
            }
            default:
                return (v, v, null);
        }
    }

    private static IReadOnlyList<string>? SplitFormats(string s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string TruncateChars(string s, int max)
    {
        var si = new StringInfo(s);
        return si.LengthInTextElements <= max ? s : si.SubstringByTextElements(0, max);
    }

    /// <summary>マルチバイト文字の途中で切らないようにバイト数で切り詰める。</summary>
    internal static string TruncateBytes(string s, int maxBytes, Encoding enc)
    {
        if (enc.GetByteCount(s) <= maxBytes) return s;
        var e = StringInfo.GetTextElementEnumerator(s);
        var sb = new StringBuilder();
        int used = 0;
        while (e.MoveNext())
        {
            var el = (string)e.Current;
            int b = enc.GetByteCount(el);
            if (used + b > maxBytes) break;
            sb.Append(el);
            used += b;
        }
        return sb.ToString();
    }

    private Func<string?[], long, string?> BuildSource(OutputField f, Dictionary<string, int> index, List<string> problems)
    {
        switch (f.SourceKind)
        {
            case SourceKind.Column:
                if (!index.TryGetValue(f.Source, out var ix))
                {
                    problems.Add($"項目「{f.Name}」: 元の列「{f.Source}」がありません");
                    return (_, _) => null;
                }
                return (src, _) => ix < src.Length ? src[ix] : null;
            case SourceKind.Constant:
                var c = f.Source;
                return (_, _) => c;
            case SourceKind.RowNumber:
                return (_, n) => n.ToString(CultureInfo.InvariantCulture);
            case SourceKind.Now:
                var fmt = string.IsNullOrEmpty(f.Source) ? "yyyy-MM-dd HH:mm:ss" : f.Source;
                var now = _now;
                return (_, _) => now.ToString(fmt, CultureInfo.InvariantCulture);
            case SourceKind.Template:
            {
                var parts = new List<(string? Literal, int Index)>();
                var tpl = f.Source;
                int pos = 0;
                foreach (Match m in TemplateToken().Matches(tpl))
                {
                    if (m.Index > pos) parts.Add((tpl[pos..m.Index], -1));
                    var name = m.Groups[1].Value;
                    if (index.TryGetValue(name, out var ti)) parts.Add((null, ti));
                    else problems.Add($"項目「{f.Name}」: ひな形の列「{name}」がありません");
                    pos = m.Index + m.Length;
                }
                if (pos < tpl.Length) parts.Add((tpl[pos..], -1));
                return (src, _) =>
                {
                    var sb = new StringBuilder();
                    foreach (var (lit, i) in parts) sb.Append(lit ?? (i < src.Length ? src[i] : null));
                    return sb.ToString();
                };
            }
            default:
                return (_, _) => null;
        }
    }

    private static Regex TemplateToken() => _templateToken;
    private static readonly Regex _templateToken = new(@"\{([^{}]+)\}", RegexOptions.Compiled);

    private static Func<string?, (string?, string?)> Ok(Func<string, string> f) => v => (v == null ? null : f(v), null);

    private static Func<string?, (string?, string?)> BuildStep(TransformStep t, MappingDefinition def, List<string> problems)
    {
        string a1 = t.Arg1, a2 = t.Arg2;
        switch (t.Kind)
        {
            case TransformKind.Trim: return Ok(s => s.Trim());
            case TransformKind.TrimStart: return Ok(s => s.TrimStart());
            case TransformKind.TrimEnd: return Ok(s => s.TrimEnd());
            case TransformKind.Upper: return Ok(s => s.ToUpperInvariant());
            case TransformKind.Lower: return Ok(s => s.ToLowerInvariant());
            case TransformKind.ToHalfWidth: return Ok(JapaneseText.ToHalfWidthAlnum);
            case TransformKind.ToFullWidth: return Ok(JapaneseText.ToFullWidthAlnum);
            case TransformKind.HalfKanaToFull: return Ok(JapaneseText.HalfKanaToFull);
            case TransformKind.FullKanaToHalf: return Ok(JapaneseText.FullKanaToHalf);
            case TransformKind.HiraganaToKatakana: return Ok(JapaneseText.HiraganaToKatakana);
            case TransformKind.Replace:
                if (a1.Length == 0) { problems.Add("置換: 置換前の文字が空です"); return v => (v, null); }
                return Ok(s => s.Replace(a1, a2, StringComparison.Ordinal));
            case TransformKind.RegexReplace:
                try
                {
                    var re = new Regex(a1, RegexOptions.Compiled, TimeSpan.FromSeconds(2));
                    return Ok(s => re.Replace(s, a2));
                }
                catch (ArgumentException ex)
                {
                    problems.Add($"正規表現「{a1}」が不正です: {ex.Message}");
                    return v => (v, null);
                }
            case TransformKind.RemoveChars:
            {
                var set = a1.ToHashSet();
                return Ok(s => new string(s.Where(c => !set.Contains(c)).ToArray()));
            }
            case TransformKind.Substring:
            {
                int start = int.TryParse(a1, out var st) && st > 0 ? st - 1 : 0;
                int? len = int.TryParse(a2, out var ln) && ln >= 0 ? ln : null;
                return Ok(s =>
                {
                    var si = new StringInfo(s);
                    if (start >= si.LengthInTextElements) return "";
                    int take = len.HasValue ? Math.Min(len.Value, si.LengthInTextElements - start) : si.LengthInTextElements - start;
                    return si.SubstringByTextElements(start, take);
                });
            }
            case TransformKind.PadLeft:
            {
                int w = int.TryParse(a1, out var x) ? x : 0;
                char pc = a2.Length > 0 ? a2[0] : '0';
                return v => (string.IsNullOrEmpty(v) ? v : v.PadLeft(w, pc), null);
            }
            case TransformKind.PadRight:
            {
                int w = int.TryParse(a1, out var x) ? x : 0;
                char pc = a2.Length > 0 ? a2[0] : ' ';
                return v => (string.IsNullOrEmpty(v) ? v : v.PadRight(w, pc), null);
            }
            case TransformKind.Prefix: return v => (string.IsNullOrEmpty(v) ? v : a1 + v, null);
            case TransformKind.Suffix: return v => (string.IsNullOrEmpty(v) ? v : v + a1, null);
            case TransformKind.DefaultIfEmpty: return v => (string.IsNullOrEmpty(v) ? a1 : v, null);
            case TransformKind.EmptyIfValue:
            {
                var set = a1.Split('|').ToHashSet(StringComparer.Ordinal);
                return v => (v != null && set.Contains(v) ? null : v, null);
            }
            case TransformKind.RemoveNewLines: return Ok(s => s.Replace("\r\n", a1).Replace("\r", a1).Replace("\n", a1));
            case TransformKind.DateReformat:
            {
                var inputs = SplitFormats(a1);
                var outFmt = string.IsNullOrEmpty(a2) ? "yyyy-MM-dd" : a2;
                return v =>
                {
                    if (string.IsNullOrWhiteSpace(v)) return (null, null);
                    return DateParsing.TryParse(v, inputs, out var d) ? (DateParsing.Format(d, outFmt), null) : (v, $"日付として読めません（入力書式: {(inputs == null ? "自動" : a1)}）");
                };
            }
            case TransformKind.WarekiToSeireki:
            {
                var outFmt = string.IsNullOrEmpty(a1) ? "yyyy-MM-dd" : a1;
                return v =>
                {
                    if (string.IsNullOrWhiteSpace(v)) return (null, null);
                    return DateParsing.TryParseWareki(v, out var d) ? (DateParsing.Format(d, outFmt), null) : (v, "和暦として読めません");
                };
            }
            case TransformKind.NumberReformat:
                return v =>
                {
                    if (string.IsNullOrWhiteSpace(v)) return (null, null);
                    return decimal.TryParse(v.Trim().Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var d)
                        ? (d.ToString(a1, CultureInfo.InvariantCulture), null)
                        : (v, "数値として読めません");
                };
            case TransformKind.CodeMap:
            {
                var table = def.CodeMaps.FirstOrDefault(m => m.Name == a1);
                if (table == null) { problems.Add($"コード変換表「{a1}」がありません"); return v => (v, null); }
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var e in table.Entries) map.TryAdd(e.From, e.To);
                var mode = table.Unmatched;
                var dflt = table.UnmatchedValue;
                return v =>
                {
                    if (v == null) return map.TryGetValue("", out var e0) ? (e0, null) : (null, null);
                    if (map.TryGetValue(v, out var to)) return (to, null);
                    return mode switch
                    {
                        "Empty" => (null, null),
                        "Error" => (v, $"変換表「{table.Name}」に無い値です"),
                        "Default" => (dflt, null),
                        _ => (v, null),
                    };
                };
            }
            case TransformKind.Split:
            {
                var sep = string.IsNullOrEmpty(a1) ? " " : a1;
                int no = int.TryParse(a2, out var k) && k > 0 ? k : 1;
                return Ok(s =>
                {
                    var parts = s.Split(sep, StringSplitOptions.RemoveEmptyEntries);
                    return no <= parts.Length ? parts[no - 1] : "";
                });
            }
            default:
                problems.Add($"未対応の変換です: {t.Kind}");
                return v => (v, null);
        }
    }

    private static Func<string?[], bool> BuildFilter(FilterCondition c, Dictionary<string, int> index, List<string> problems)
    {
        if (!index.TryGetValue(c.Column, out var ix))
        {
            problems.Add($"抽出条件: 列「{c.Column}」がありません");
            return _ => true;
        }
        string val = c.Value;
        string? Get(string?[] s) => ix < s.Length ? s[ix] : null;
        switch (c.Operator)
        {
            case FilterOperator.Equals: return s => (Get(s) ?? "") == val;
            case FilterOperator.NotEquals: return s => (Get(s) ?? "") != val;
            case FilterOperator.Contains: return s => (Get(s) ?? "").Contains(val, StringComparison.Ordinal);
            case FilterOperator.NotContains: return s => !(Get(s) ?? "").Contains(val, StringComparison.Ordinal);
            case FilterOperator.StartsWith: return s => (Get(s) ?? "").StartsWith(val, StringComparison.Ordinal);
            case FilterOperator.IsEmpty: return s => string.IsNullOrWhiteSpace(Get(s));
            case FilterOperator.IsNotEmpty: return s => !string.IsNullOrWhiteSpace(Get(s));
            case FilterOperator.InList:
            {
                var set = val.Split('|').ToHashSet(StringComparer.Ordinal);
                return s => set.Contains(Get(s) ?? "");
            }
            case FilterOperator.Regex:
                try
                {
                    var re = new Regex(val, RegexOptions.Compiled, TimeSpan.FromSeconds(2));
                    return s => re.IsMatch(Get(s) ?? "");
                }
                catch (ArgumentException ex)
                {
                    problems.Add($"抽出条件の正規表現「{val}」が不正です: {ex.Message}");
                    return _ => true;
                }
            case FilterOperator.GreaterThan:
            case FilterOperator.LessThan:
            {
                int sign = c.Operator == FilterOperator.GreaterThan ? 1 : -1;
                bool numeric = decimal.TryParse(val, NumberStyles.Number, CultureInfo.InvariantCulture, out var dv);
                DateTime dd = default;
                bool date = !numeric && DateParsing.TryParse(val, null, out dd);
                return s =>
                {
                    var x = Get(s);
                    if (string.IsNullOrWhiteSpace(x)) return false;
                    if (numeric && decimal.TryParse(x.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var xv))
                        return Math.Sign(xv.CompareTo(dv)) == sign;
                    if (date && DateParsing.TryParse(x, null, out var xd)) return Math.Sign(xd.CompareTo(dd)) == sign;
                    return Math.Sign(string.CompareOrdinal(x, val)) == sign;
                };
            }
            default:
                return _ => true;
        }
    }
}

public sealed class MappingException(IReadOnlyList<string> problems)
    : Exception("変換定義に誤りがあります:\n" + string.Join("\n", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}
