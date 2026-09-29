using System.Globalization;
using System.Text;

namespace DataMigration.Core.Text;

/// <summary>全角/半角の変換と、移行時に問題になる文字の判定。</summary>
public static class JapaneseText
{
    // 半角カナ → 全角カナ（濁点・半濁点は後段で合成する）
    private const string HalfKana = "｡｢｣､･ｦｧｨｩｪｫｬｭｮｯｰｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝﾞﾟ";
    private const string FullKana = "。「」、・ヲァィゥェォャュョッーアイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワン゛゜";

    private static readonly Dictionary<char, char> HalfToFullKana = BuildMap(HalfKana, FullKana);
    private static readonly Dictionary<char, char> FullToHalfKana = BuildMap(FullKana, HalfKana);

    private static Dictionary<char, char> BuildMap(string from, string to)
    {
        var d = new Dictionary<char, char>();
        for (int i = 0; i < from.Length; i++) d[from[i]] = to[i];
        return d;
    }

    /// <summary>全角英数記号・全角スペースを半角にする（カナはそのまま）。</summary>
    public static string ToHalfWidthAlnum(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c >= '！' && c <= '～') sb.Append((char)(c - 0xFEE0));
            else if (c == '　') sb.Append(' ');
            else if (c == '￥') sb.Append('\\');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>半角英数記号・半角スペースを全角にする。</summary>
    public static string ToFullWidthAlnum(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c >= '!' && c <= '~') sb.Append((char)(c + 0xFEE0));
            else if (c == ' ') sb.Append('　');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>半角カナを全角カナにする。ｶﾞ のような濁点付きは1文字（ガ）に合成する。</summary>
    public static string HalfKanaToFull(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!HalfToFullKana.TryGetValue(c, out var full))
            {
                sb.Append(c);
                continue;
            }
            if (i + 1 < s.Length && (s[i + 1] == 'ﾞ' || s[i + 1] == 'ﾟ'))
            {
                var combined = (full.ToString() + (s[i + 1] == 'ﾞ' ? "゙" : "゚")).Normalize(NormalizationForm.FormC);
                if (combined.Length == 1)
                {
                    sb.Append(combined);
                    i++;
                    continue;
                }
                if (full == 'ウ' && s[i + 1] == 'ﾞ')
                {
                    sb.Append('ヴ');
                    i++;
                    continue;
                }
            }
            sb.Append(full);
        }
        return sb.ToString();
    }

    /// <summary>全角カナを半角カナにする（ガ→ｶﾞ）。旧システムの半角カナ項目向け。</summary>
    public static string FullKanaToHalf(string s)
    {
        var sb = new StringBuilder(s.Length * 2);
        foreach (var c in s)
        {
            if (FullToHalfKana.TryGetValue(c, out var half))
            {
                sb.Append(half);
                continue;
            }
            // 濁音・半濁音は分解して基底文字＋ﾞ/ﾟにする
            var d = c.ToString().Normalize(NormalizationForm.FormD);
            if (d.Length == 2 && FullToHalfKana.TryGetValue(d[0], out var baseHalf))
            {
                sb.Append(baseHalf).Append(d[1] == '゙' ? 'ﾞ' : 'ﾟ');
                continue;
            }
            if (c == 'ヴ') { sb.Append("ｳﾞ"); continue; }
            // ひらがなはカタカナ扱いで半角化する
            if (c >= 'ぁ' && c <= 'ゖ')
            {
                var kata = (char)(c + 0x60);
                if (FullToHalfKana.TryGetValue(kata, out var h2)) { sb.Append(h2); continue; }
                var dk = kata.ToString().Normalize(NormalizationForm.FormD);
                if (dk.Length == 2 && FullToHalfKana.TryGetValue(dk[0], out var bh))
                {
                    sb.Append(bh).Append(dk[1] == '゙' ? 'ﾞ' : 'ﾟ');
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>ひらがなをカタカナにする。</summary>
    public static string HiraganaToKatakana(string s)
    {
        var arr = s.ToCharArray();
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i] >= 'ぁ' && arr[i] <= 'ゖ') arr[i] = (char)(arr[i] + 0x60);
        }
        return new string(arr);
    }

    /// <summary>全角の英字・数字（全角記号は含めない）。</summary>
    public static bool IsFullWidthAlnum(char c) => (c >= '０' && c <= '９') || (c >= 'Ａ' && c <= 'Ｚ') || (c >= 'ａ' && c <= 'ｚ');

    public static bool IsHalfWidthKana(char c) => c >= '｡' && c <= 'ﾟ';

    /// <summary>
    /// CP932 で表せるが JIS X 0208 外の文字（NEC特殊文字・NEC選定IBM拡張・IBM拡張）。
    /// ①・㈱・髙 など。移行先が JIS 準拠だと化ける。
    /// </summary>
    public static bool IsVendorSpecific(char c)
    {
        if (char.IsSurrogate(c) || c < 0x80) return false;
        Span<byte> buf = stackalloc byte[4];
        try
        {
            int n = StrictCp932.GetBytes([c], buf);
            if (n != 2) return false;
            int code = (buf[0] << 8) | buf[1];
            return (code >= 0x8740 && code <= 0x879C)    // NEC特殊文字（13区）
                || (code >= 0xED40 && code <= 0xEEFC)    // NEC選定IBM拡張
                || (code >= 0xFA40 && code <= 0xFC4B);   // IBM拡張
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>CP932（Shift_JIS）に変換できない文字か（絵文字・JIS第3/4水準の一部など）。</summary>
    public static bool IsNotInCp932(string s, int index, out int length)
    {
        length = char.IsSurrogatePair(s, index) ? 2 : 1;
        if (s[index] < 0x80) return false;
        try
        {
            StrictCp932.GetByteCount(s.AsSpan(index, length));
            return false;
        }
        catch (EncoderFallbackException)
        {
            return true;
        }
    }

    private static Encoding? _strictCp932;
    private static Encoding StrictCp932 => _strictCp932 ??= CreateStrict();

    private static Encoding CreateStrict()
    {
        TextEncodings.EnsureRegistered();
        return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    /// <summary>値の「形」を表す文字列（9=数字、A=英字、ｶ=半角カナ、カ=かな、漢=漢字）。パターン集計用。</summary>
    public static string Shape(string s, int maxLength = 40)
    {
        var sb = new StringBuilder(Math.Min(s.Length, maxLength));
        foreach (var c in s)
        {
            if (sb.Length >= maxLength) { sb.Append('…'); break; }
            if (c >= '0' && c <= '9') sb.Append('9');
            else if (c >= '０' && c <= '９') sb.Append('９');
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) sb.Append('A');
            else if ((c >= 'Ａ' && c <= 'Ｚ') || (c >= 'ａ' && c <= 'ｚ')) sb.Append('Ａ');
            else if (IsHalfWidthKana(c)) sb.Append('ｶ');
            else if ((c >= 'ぁ' && c <= 'ゖ') || (c >= 'ァ' && c <= 'ヺ') || c == 'ー') sb.Append('カ');
            else if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherLetter) sb.Append('漢');
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
