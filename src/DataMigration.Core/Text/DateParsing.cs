using System.Globalization;
using System.Text.RegularExpressions;

namespace DataMigration.Core.Text;

/// <summary>日付文字列の解析。旧システムに多い yyyyMMdd・スラッシュ区切り・和暦に対応する。</summary>
public static partial class DateParsing
{
    /// <summary>自動判定で試す書式（順番に意味がある：先に一致したものを採用）。</summary>
    public static IReadOnlyList<string> KnownFormats { get; } =
    [
        "yyyy/MM/dd",
        "yyyy-MM-dd",
        "yyyyMMdd",
        "yyyy/M/d",
        "yyyy-M-d",
        "yyyy.MM.dd",
        "yyyy年M月d日",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss",
        "yyyy/M/d H:mm:ss",
        "yyyy/M/d H:mm",
        "yyyy/MM/dd HH:mm",
        "yyyy-MM-dd HH:mm",
        "yyyyMMddHHmmss",
        "yyyy-MM-dd HH:mm:ss.fff",
        "yyyy-MM-ddTHH:mm:ss.fffZ",
        "yyyy-MM-ddTHH:mm:ssZ",
        "yyyy/MM",
        "yyyyMM",
    ];

    /// <summary>和暦を表す擬似書式名（書式一覧に並べて扱う）。</summary>
    public const string WarekiFormat = "和暦";

    public static bool HasTime(string format) => format.Contains('H') || format.Contains('h');

    public static bool TryParseExact(string s, string format, out DateTime value)
    {
        if (format == WarekiFormat) return TryParseWareki(s, out value);
        return DateTime.TryParseExact(s, format, CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out value)
            && value.Year >= 1800 && value.Year <= 2200;
    }

    /// <summary>候補書式のいずれかで解析する。formats が空なら既知書式＋和暦を試す。</summary>
    public static bool TryParse(string s, IReadOnlyList<string>? formats, out DateTime value)
    {
        s = s.Trim();
        var list = formats is { Count: > 0 } ? formats : AutoFormats;
        foreach (var f in list)
        {
            if (TryParseExact(s, f, out value)) return true;
        }
        value = default;
        return false;
    }

    private static readonly string[] AutoFormats = [.. KnownFormats, WarekiFormat];

    // 令和6年4月1日 / R6.4.1 / R06/04/01 / H31-04-30 / 平成元年5月1日 / S64.1.7
    [GeneratedRegex(@"^(?<era>明治|大正|昭和|平成|令和|[MTSHRmtshr])\s*(?<y>元|\d{1,2})\s*[年\./\-]\s*(?<m>\d{1,2})\s*[月\./\-]\s*(?<d>\d{1,2})\s*日?$")]
    private static partial Regex WarekiRegex();

    public static bool TryParseWareki(string s, out DateTime value)
    {
        value = default;
        var m = WarekiRegex().Match(s.Trim());
        if (!m.Success) return false;
        int start = m.Groups["era"].Value switch
        {
            "明治" or "M" or "m" => 1868,
            "大正" or "T" or "t" => 1912,
            "昭和" or "S" or "s" => 1926,
            "平成" or "H" or "h" => 1989,
            "令和" or "R" or "r" => 2019,
            _ => 0,
        };
        if (start == 0) return false;
        int y = m.Groups["y"].Value == "元" ? 1 : int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
        int month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        int day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
        int year = start + y - 1;
        if (month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        value = new DateTime(year, month, day);
        return true;
    }

    /// <summary>西暦日付を和暦文字列（令和6年4月1日）にする。</summary>
    public static string ToWareki(DateTime d)
    {
        var cal = new JapaneseCalendar();
        var ci = new CultureInfo("ja-JP") { DateTimeFormat = { Calendar = cal } };
        var era = ci.DateTimeFormat.GetEraName(cal.GetEra(d));
        int y = cal.GetYear(d);
        return $"{era}{(y == 1 ? "元" : y.ToString(CultureInfo.InvariantCulture))}年{d.Month}月{d.Day}日";
    }

    /// <summary>出力書式で整形する。書式が「和暦」なら和暦文字列にする。</summary>
    public static string Format(DateTime d, string? format)
    {
        if (string.IsNullOrEmpty(format)) return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (format == WarekiFormat) return ToWareki(d);
        return d.ToString(format, CultureInfo.InvariantCulture);
    }
}
