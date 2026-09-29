using System.Text;

namespace DataMigration.Core.Text;

/// <summary>
/// 文字コードの一覧・取得・自動判定。
/// 他システムの出力は Shift_JIS(CP932)・EUC-JP・UTF-16 が混在するため、
/// .NET 既定では使えないコードページを最初に登録しておく。
/// </summary>
public static class TextEncodings
{
    public const string Auto = "自動判定";
    public const string Utf8 = "UTF-8";
    public const string Utf8Bom = "UTF-8 (BOM付き)";
    public const string ShiftJis = "Shift_JIS";
    public const string EucJp = "EUC-JP";
    public const string Utf16Le = "UTF-16LE";
    public const string Utf16Be = "UTF-16BE";

    static TextEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>読み込み側で選べる文字コード（先頭は自動判定）。</summary>
    public static IReadOnlyList<string> InputNames { get; } = [Auto, Utf8, ShiftJis, EucJp, Utf16Le, Utf16Be];

    /// <summary>出力側で選べる文字コード。</summary>
    public static IReadOnlyList<string> OutputNames { get; } = [Utf8, Utf8Bom, ShiftJis, EucJp, Utf16Le, Utf16Be];

    public static void EnsureRegistered()
    {
        // 静的コンストラクタを確実に走らせるための空呼び出し
    }

    /// <summary>表示名から Encoding を得る（読み込み用。BOM は読み飛ばされる）。</summary>
    public static Encoding Get(string name) => name switch
    {
        Utf8 or Auto => new UTF8Encoding(false),
        Utf8Bom => new UTF8Encoding(true),
        ShiftJis => Encoding.GetEncoding(932),
        EucJp => Encoding.GetEncoding(51932),
        Utf16Le => new UnicodeEncoding(false, false),
        Utf16Be => new UnicodeEncoding(true, false),
        _ => throw new ArgumentException($"未対応の文字コードです: {name}", nameof(name)),
    };

    /// <summary>出力用。BOM を付けるかどうかは表示名で決まる（UTF-16 は BOM 付き）。</summary>
    public static Encoding GetForOutput(string name) => name switch
    {
        Utf8 => new UTF8Encoding(false),
        Utf8Bom => new UTF8Encoding(true),
        Utf16Le => new UnicodeEncoding(false, true),
        Utf16Be => new UnicodeEncoding(true, true),
        _ => Get(name),
    };

    /// <summary>変換できない文字で例外を出す Encoding（固定長のバイト数計算や変換可否の検査用）。</summary>
    public static Encoding GetStrict(string name)
    {
        var baseEnc = Get(name == Utf8Bom ? Utf8 : name);
        return Encoding.GetEncoding(baseEnc.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    /// <summary>CP932。バイト数の計算や機種依存文字の判定に使う。</summary>
    public static Encoding Cp932 => Encoding.GetEncoding(932);

    /// <summary>
    /// ファイル先頭のバイト列から文字コードを推定する。
    /// BOM → UTF-16 の0バイト分布 → UTF-8 として厳密に読めるか → Shift_JIS/EUC-JP の順に判定する。
    /// </summary>
    public static string Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return Utf8;
        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE) return Utf16Le;
        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF) return Utf16Be;
        if (head.Length == 0) return Utf8;

        // BOM なし UTF-16: 偶数/奇数位置に 0 が偏る
        int zeroEven = 0, zeroOdd = 0;
        int sample = Math.Min(head.Length, 4096);
        for (int i = 0; i < sample; i++)
        {
            if (head[i] != 0) continue;
            if (i % 2 == 0) zeroEven++; else zeroOdd++;
        }
        if (zeroOdd > sample / 8 && zeroEven <= sample / 64) return Utf16Le;
        if (zeroEven > sample / 8 && zeroOdd <= sample / 64) return Utf16Be;

        bool ascii = true;
        foreach (var b in head)
        {
            if (b >= 0x80) { ascii = false; break; }
        }
        if (ascii) return Utf8;

        if (IsValidUtf8(head)) return Utf8;

        EnsureRegistered();
        if (CanDecodeStrict(head, 932)) return ShiftJis;
        if (CanDecodeStrict(head, 51932)) return EucJp;
        return ShiftJis;
    }

    public static string Detect(string path)
    {
        using var fs = File.OpenRead(path);
        var buf = new byte[64 * 1024];
        int n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
        return Detect(buf.AsSpan(0, n));
    }

    /// <summary>末尾で途切れたマルチバイト文字は許容して UTF-8 として正しいかを調べる。</summary>
    internal static bool IsValidUtf8(ReadOnlySpan<byte> data)
    {
        int i = 0;
        while (i < data.Length)
        {
            byte b = data[i];
            int need;
            if (b < 0x80) { i++; continue; }
            else if (b >= 0xC2 && b <= 0xDF) need = 1;
            else if (b >= 0xE0 && b <= 0xEF) need = 2;
            else if (b >= 0xF0 && b <= 0xF4) need = 3;
            else return false;

            if (i + need >= data.Length) return true; // 途中で切れた最後の文字
            for (int k = 1; k <= need; k++)
            {
                if ((data[i + k] & 0xC0) != 0x80) return false;
            }
            i += need + 1;
        }
        return true;
    }

    private static bool CanDecodeStrict(ReadOnlySpan<byte> data, int codePage)
    {
        var enc = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        // 末尾の途切れを避けるため、最後の改行までで判定する
        int cut = data.LastIndexOf((byte)'\n');
        var span = cut > 0 ? data[..(cut + 1)] : data;
        try
        {
            enc.GetCharCount(span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
