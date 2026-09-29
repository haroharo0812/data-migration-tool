using System.Globalization;
using System.Text;
using DataMigration.Core.Text;

namespace DataMigration.Core.Analysis;

/// <summary>
/// 1列分の値を1件ずつ受け取り、型・長さ・分布・移行時の注意点を集計する。
/// 行数が多くてもメモリが一定になるよう、ユニーク数は64bitハッシュで、頻出値は上限付きで数える。
/// </summary>
public sealed class ColumnProfiler
{
    public const int DistinctCap = 1_000_000;
    public const int ValueCountCap = 1_000;
    public const int PatternCap = 200;
    public const int CodeCardinalityLimit = 50;

    private static readonly string[] DateFormats = [.. DateParsing.KnownFormats, DateParsing.WarekiFormat];
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    private readonly string _name;
    private readonly int _ordinal;
    private long _total;
    private long _nulls;
    private readonly HashSet<ulong> _distinct = [];
    private bool _distinctCapped;
    private readonly Dictionary<string, long> _values = new(StringComparer.Ordinal);
    private bool _valuesOverflow;
    private readonly Dictionary<string, long> _patterns = new(StringComparer.Ordinal);
    private readonly List<string> _samples = [];
    private int _minLen = int.MaxValue;
    private int _maxLen;
    private int _maxSjis;
    private int _maxUtf8;
    private string? _min;
    private string? _max;

    // 型の候補（1件でも外れたら false）
    private bool _allInt = true;
    private bool _allDecimal = true;
    private bool _allBool = true;
    private long _intMin = long.MaxValue;
    private long _intMax = long.MinValue;
    private int _intDigits;
    private int _fracDigits;
    private ulong _dateMask;   // DateFormats の各書式で全件読めたか（ビット）

    private long _leadingZero;
    private long _thousands;
    private long _edgeSpace;
    private long _newline;
    private long _fullAlnum;
    private long _halfKana;
    private long _vendor;
    private long _notSjis;
    private readonly HashSet<string> _vendorSamples = [];
    private readonly HashSet<string> _notSjisSamples = [];

    public ColumnProfiler(int ordinal, string name)
    {
        _ordinal = ordinal;
        _name = name;
        _dateMask = DateFormats.Length >= 64 ? ulong.MaxValue : (1UL << DateFormats.Length) - 1;
    }

    public void Add(string? value)
    {
        _total++;
        if (value == null || value.Length == 0)
        {
            _nulls++;
            return;
        }

        // ユニーク数
        if (!_distinctCapped)
        {
            _distinct.Add(Fnv1a64(value));
            if (_distinct.Count >= DistinctCap) _distinctCapped = true;
        }
        // 頻出値（上限を超えたら新しい値は数えない）
        if (_values.TryGetValue(value, out var cnt)) _values[value] = cnt + 1;
        else if (_values.Count < ValueCountCap) _values[value] = 1;
        else _valuesOverflow = true;

        var shape = JapaneseText.Shape(value);
        if (_patterns.TryGetValue(shape, out var pc)) _patterns[shape] = pc + 1;
        else if (_patterns.Count < PatternCap) _patterns[shape] = 1;

        if (_samples.Count < 5 && !_samples.Contains(value)) _samples.Add(value);

        int len = new StringInfo(value).LengthInTextElements;
        if (len < _minLen) _minLen = len;
        if (len > _maxLen) _maxLen = len;
        int sj = TextEncodings.Cp932.GetByteCount(value);
        if (sj > _maxSjis) _maxSjis = sj;
        int u8 = Utf8.GetByteCount(value);
        if (u8 > _maxUtf8) _maxUtf8 = u8;
        if (_min == null || string.CompareOrdinal(value, _min) < 0) _min = value;
        if (_max == null || string.CompareOrdinal(value, _max) > 0) _max = value;

        CheckCharacters(value);
        CheckTypes(value);
    }

    private void CheckCharacters(string v)
    {
        if (char.IsWhiteSpace(v[0]) || char.IsWhiteSpace(v[^1])) _edgeSpace++;
        if (v.Contains('\n') || v.Contains('\r')) _newline++;

        bool full = false, half = false, vendor = false, notSjis = false;
        for (int i = 0; i < v.Length; i++)
        {
            char c = v[i];
            if (c < 0x80) continue;
            if (!full && JapaneseText.IsFullWidthAlnum(c)) full = true;
            if (!half && JapaneseText.IsHalfWidthKana(c)) half = true;
            if (JapaneseText.IsNotInCp932(v, i, out int l))
            {
                notSjis = true;
                if (_notSjisSamples.Count < 10) _notSjisSamples.Add(v.Substring(i, l));
                i += l - 1;
                continue;
            }
            if (JapaneseText.IsVendorSpecific(c))
            {
                vendor = true;
                if (_vendorSamples.Count < 10) _vendorSamples.Add(c.ToString());
            }
        }
        if (full) _fullAlnum++;
        if (half) _halfKana++;
        if (vendor) _vendor++;
        if (notSjis) _notSjis++;
    }

    private void CheckTypes(string raw)
    {
        var v = raw.Trim();

        if (_allBool && !IsBoolToken(v)) _allBool = false;

        if (_allInt || _allDecimal)
        {
            bool hasThousands = v.Contains(',');
            var s = hasThousands ? v.Replace(",", "") : v;
            if (hasThousands && !LooksLikeThousands(v)) { _allInt = false; _allDecimal = false; }
            else
            {
                if (hasThousands) _thousands++;
                if (s.Length > 1 && s[0] == '0' && s.All(char.IsAsciiDigit)) _leadingZero++;
                if (_allInt)
                {
                    if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                    {
                        if (n < _intMin) _intMin = n;
                        if (n > _intMax) _intMax = n;
                    }
                    else _allInt = false;
                }
                if (_allDecimal)
                {
                    if (decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
                    {
                        var digits = s.TrimStart('-', '+');
                        int dot = digits.IndexOf('.');
                        int ip = dot < 0 ? digits.Length : dot;
                        int fp = dot < 0 ? 0 : digits.Length - dot - 1;
                        var intPart = digits[..ip].TrimStart('0');
                        _intDigits = Math.Max(_intDigits, Math.Max(1, intPart.Length));
                        _fracDigits = Math.Max(_fracDigits, fp);
                    }
                    else _allDecimal = false;
                }
            }
        }

        if (_dateMask != 0)
        {
            for (int i = 0; i < DateFormats.Length; i++)
            {
                ulong bit = 1UL << i;
                if ((_dateMask & bit) == 0) continue;
                if (!DateParsing.TryParseExact(v, DateFormats[i], out _)) _dateMask &= ~bit;
            }
        }
    }

    private static bool LooksLikeThousands(string v)
    {
        // 1,234,567 / -1,234.5 の形だけを桁区切りとみなす（"1,2" のような値は別物）
        var s = v.TrimStart('-', '+');
        int dot = s.IndexOf('.');
        var ip = dot < 0 ? s : s[..dot];
        var groups = ip.Split(',');
        if (groups[0].Length is < 1 or > 3) return false;
        for (int i = 1; i < groups.Length; i++) if (groups[i].Length != 3) return false;
        return ip.Replace(",", "").All(char.IsAsciiDigit);
    }

    private static bool IsBoolToken(string v) =>
        v is "0" or "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase);

    internal static ulong Fnv1a64(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var c in s)
        {
            h ^= (byte)c;
            h *= 1099511628211UL;
            h ^= (byte)(c >> 8);
            h *= 1099511628211UL;
        }
        return h;
    }

    public ColumnProfile Build()
    {
        long nonNull = _total - _nulls;
        var p = new ColumnProfile
        {
            Ordinal = _ordinal,
            Name = _name,
            Total = _total,
            NullCount = _nulls,
            DistinctCount = _distinct.Count,
            DistinctCapped = _distinctCapped,
            MinLength = nonNull > 0 ? _minLen : 0,
            MaxLength = _maxLen,
            MaxBytesSjis = _maxSjis,
            MaxBytesUtf8 = _maxUtf8,
            MinValue = _min,
            MaxValue = _max,
            LeadingZeroCount = _leadingZero,
            ThousandsSeparatorCount = _thousands,
            WhitespaceEdgeCount = _edgeSpace,
            NewLineCount = _newline,
            FullWidthAlnumCount = _fullAlnum,
            HalfWidthKanaCount = _halfKana,
            VendorCharCount = _vendor,
            NotSjisCount = _notSjis,
            VendorCharSamples = _vendorSamples.Count > 0 ? string.Join(" ", _vendorSamples) : null,
            NotSjisSamples = _notSjisSamples.Count > 0 ? string.Join(" ", _notSjisSamples) : null,
            Samples = [.. _samples],
        };

        for (int i = 0; i < DateFormats.Length; i++)
        {
            if ((_dateMask & (1UL << i)) != 0) p.DateFormatsMatched.Add(DateFormats[i]);
        }

        p.TopPatterns = _patterns.OrderByDescending(kv => kv.Value).Take(10).Select(kv => new ValueCount { Value = kv.Key, Count = kv.Value }).ToList();
        if (!_valuesOverflow || p.DistinctCount <= ValueCountCap)
            p.TopValues = _values.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(CodeCardinalityLimit).Select(kv => new ValueCount { Value = kv.Key, Count = kv.Value }).ToList();
        else
            p.TopValues = _values.Where(kv => kv.Value > 1).OrderByDescending(kv => kv.Value).Take(10).Select(kv => new ValueCount { Value = kv.Key, Count = kv.Value }).ToList();

        Infer(p, nonNull);
        // 日付・小数・真偽は偶然一意になりやすくキーには向かないので、文字列と整数だけを候補にする
        p.IsKeyCandidate = nonNull > 0 && _nulls == 0 && !_distinctCapped && p.DistinctCount == nonNull && p.Kind is InferredKind.Text or InferredKind.Integer && _total > 1;
        // 文字列は50種類以下、数値は10種類以下（行番号・数量のような小さい数を拾わないため）をコード値候補とする
        int codeLimit = p.Kind == InferredKind.Integer ? 10 : CodeCardinalityLimit;
        p.LooksLikeCode = nonNull >= 20 && p.DistinctCount <= codeLimit && !_distinctCapped
                          && p.DistinctCount < nonNull / 2 && p.Kind is InferredKind.Text or InferredKind.Integer or InferredKind.Boolean;
        AddNotes(p, nonNull);
        return p;
    }

    private void Infer(ColumnProfile p, long nonNull)
    {
        if (nonNull == 0)
        {
            p.Kind = InferredKind.Empty;
            p.SqlType = "NVARCHAR(10)";
            return;
        }

        // 先頭ゼロのある数字列は「コード」として文字列のまま扱う（数値にすると 001 が 1 になる）
        bool keepAsText = _leadingZero > 0;

        // yyyyMMdd は整数としても読めるが、全件が実在日付なら日付を優先する
        var dateFmt = p.DateFormatsMatched.FirstOrDefault();
        if (dateFmt != null)
        {
            bool numericLike = dateFmt is "yyyyMMdd" or "yyyyMM" or "yyyyMMddHHmmss";
            // 数字だけの書式は、値の種類が少なすぎると偶然一致の可能性があるので件数で絞る
            if (!numericLike || p.DistinctCount >= 3)
            {
                p.Kind = DateParsing.HasTime(dateFmt) ? InferredKind.DateTime : InferredKind.Date;
                p.DateFormat = dateFmt;
                p.SqlType = p.Kind == InferredKind.Date ? "DATE" : "DATETIME2(0)";
                if (dateFmt is "yyyy/MM" or "yyyyMM") p.SqlType = "DATE";
                return;
            }
        }

        if (_allBool && p.DistinctCount <= 2)
        {
            p.Kind = InferredKind.Boolean;
            p.SqlType = "BIT";
            return;
        }

        if (!keepAsText && _allInt)
        {
            p.Kind = InferredKind.Integer;
            p.SqlType = _intMin >= int.MinValue && _intMax <= int.MaxValue ? "INT" : "BIGINT";
            return;
        }
        if (!keepAsText && _allDecimal)
        {
            p.Kind = InferredKind.Decimal;
            p.DecimalScale = _fracDigits;
            p.DecimalPrecision = Math.Min(38, _intDigits + _fracDigits);
            p.SqlType = $"DECIMAL({Math.Max(p.DecimalPrecision, 1)},{p.DecimalScale})";
            return;
        }

        p.Kind = InferredKind.Text;
        p.SqlType = TextSqlType(_maxLen, p.FixedLength);
    }

    internal static string TextSqlType(int maxLen, bool fixedLength)
    {
        if (maxLen > 4000) return "NVARCHAR(MAX)";
        if (fixedLength && maxLen <= 20) return $"NCHAR({Math.Max(1, maxLen)})";
        int n = maxLen <= 10 ? Math.Max(1, maxLen) : (int)Math.Ceiling(maxLen / 10.0) * 10;
        return $"NVARCHAR({Math.Min(n, 4000)})";
    }

    private void AddNotes(ColumnProfile p, long nonNull)
    {
        var n = p.Notes;
        if (p.Kind == InferredKind.Empty) n.Add("全件が空です。移行先で不要な項目か確認してください");
        if (_leadingZero > 0 && (_allInt || _allDecimal))
            n.Add($"先頭ゼロの数字が {_leadingZero:N0} 件あります。数値型にするとゼロが落ちるため文字列として扱います");
        if (_thousands > 0 && p.Kind is InferredKind.Integer or InferredKind.Decimal)
            n.Add($"桁区切りカンマ付きの数値が {_thousands:N0} 件あります（出力時にカンマを除去してください）");
        if (DateFamilies(p.DateFormatsMatched) > 1)
            n.Add($"複数の日付書式で読めます（{string.Join(" / ", p.DateFormatsMatched.Take(3))}）。先頭の書式を採用しました");
        if (p.Kind == InferredKind.Text && nonNull > 0)
        {
            int dateHits = CountDateLike();
            if (dateHits > 0 && dateHits * 10 >= p.TopPatterns.Sum(x => x.Count) * 8)
                n.Add("大半が日付ですが書式が混在しているか、日付として読めない値があります");
        }
        if (_edgeSpace > 0) n.Add($"前後に空白のある値が {_edgeSpace:N0} 件あります（トリム推奨）");
        if (_newline > 0) n.Add($"改行を含む値が {_newline:N0} 件あります。移行先が改行を受け付けるか確認してください");
        if (_fullAlnum > 0) n.Add($"全角英数字を含む値が {_fullAlnum:N0} 件あります");
        if (_halfKana > 0) n.Add($"半角カナを含む値が {_halfKana:N0} 件あります");
        if (_vendor > 0) n.Add($"機種依存文字（{p.VendorCharSamples}）を含む値が {_vendor:N0} 件あります。JIS 準拠の移行先では化けます");
        if (_notSjis > 0) n.Add($"Shift_JIS に変換できない文字（{p.NotSjisSamples}）を含む値が {_notSjis:N0} 件あります。Shift_JIS で出力すると失われます");
        if (p.FixedLength && p.Kind == InferredKind.Text && p.MaxLength > 1) n.Add($"全件 {p.MaxLength} 文字の固定長です（コード値の可能性）");
        if (p.LooksLikeCode) n.Add($"値の種類が {p.DistinctCount} 種類しかありません。コード値として変換表を用意できます");
        if (p.NullRate > 0 && p.NullRate < 0.01 && p.IsKeyCandidate == false && p.DistinctCount == nonNull)
            n.Add("空の行を除けば一意です（キー候補にするには空の扱いを決めてください）");
        if (p.Kind == InferredKind.Text && p.MaxLength > 255) n.Add("255文字を超える値があります（SharePoint の1行テキストに入りません）");
        if (p.Kind == InferredKind.Text && p.MaxLength > 4000) n.Add("4,000文字を超える値があります（Dataverse の文字列列に入りません。複数行テキストにしてください）");
    }

    /// <summary>ゼロ埋めの有無だけが違う書式（yyyy/MM/dd と yyyy/M/d）は同じ系統として数える。</summary>
    internal static int DateFamilies(IEnumerable<string> formats) =>
        formats.Select(f => f.Replace("MM", "M").Replace("dd", "d").Replace("HH", "H")).Distinct().Count();

    private int CountDateLike()
    {
        int hits = 0;
        foreach (var kv in _patterns)
        {
            var s = kv.Key;
            if (s is "9999/99/99" or "9999-99-99" or "99999999" or "9999/9/9" or "9999/99/9" or "9999/9/99")
                hits += (int)Math.Min(kv.Value, int.MaxValue);
        }
        return hits;
    }
}
