using System.Globalization;
using System.Text;
using DataMigration.Core.Import;
using DataMigration.Core.Text;

namespace DataMigration.Core.Samples;

/// <summary>
/// 動作確認用に「旧販売管理システムの出力」を模したファイルを作る。
/// 実データでよく出会う崩れ（先頭ゼロのコード・桁区切り付き金額・半角カナ・機種依存文字・
/// 囲み内の改行・和暦・列数の足りない行）を意図的に混ぜる。
/// </summary>
public static class SampleDataGenerator
{
    private static readonly string[] Sei = ["佐藤", "鈴木", "高橋", "田中", "伊藤", "渡辺", "山本", "中村", "小林", "加藤", "吉田", "山田", "髙橋", "斉藤", "松本"];
    private static readonly string[] SeiKana = ["ｻﾄｳ", "ｽｽﾞｷ", "ﾀｶﾊｼ", "ﾀﾅｶ", "ｲﾄｳ", "ﾜﾀﾅﾍﾞ", "ﾔﾏﾓﾄ", "ﾅｶﾑﾗ", "ｺﾊﾞﾔｼ", "ｶﾄｳ", "ﾖｼﾀﾞ", "ﾔﾏﾀﾞ", "ﾀｶﾊｼ", "ｻｲﾄｳ", "ﾏﾂﾓﾄ"];
    private static readonly string[] Corp = ["商事", "工業", "建設", "物産", "電機", "製作所", "運輸", "食品"];
    private static readonly string[] Pref = ["東京都千代田区", "東京都港区", "神奈川県横浜市西区", "大阪府大阪市北区", "愛知県名古屋市中区", "福岡県福岡市博多区", "北海道札幌市中央区", "宮城県仙台市青葉区"];

    public sealed record Generated(string Path, long Rows, string Description, SourceOptions Options);

    public static List<Generated> Generate(string folder, int customers = 2000, int orders = 50000, int seed = 20260930)
    {
        TextEncodings.EnsureRegistered();
        Directory.CreateDirectory(folder);
        var rnd = new Random(seed);
        return
        [
            Customers(Path.Combine(folder, "旧販売_顧客マスタ.csv"), customers, rnd),
            Orders(Path.Combine(folder, "旧販売_受注明細.tsv"), orders, customers, rnd),
            Products(Path.Combine(folder, "旧販売_商品マスタ.dat"), rnd),
        ];
    }

    /// <summary>顧客マスタ（Shift_JIS・CSV・ヘッダーあり）。</summary>
    public static Generated Customers(string path, int count, Random rnd)
    {
        using var w = new StreamWriter(path, false, TextEncodings.Get(TextEncodings.ShiftJis));
        w.NewLine = "\r\n";
        w.WriteLine("顧客CD,顧客名,顧客名ｶﾅ,郵便番号,住所,電話番号,取引区分,与信限度額,登録日,最終取引日,担当者生年月日,削除ﾌﾗｸﾞ,備考");
        for (int i = 1; i <= count; i++)
        {
            int k = rnd.Next(Sei.Length);
            bool corp = rnd.Next(3) > 0;
            string name = corp ? $"{(rnd.Next(4) == 0 ? "㈱" : "株式会社")}{Sei[k]}{Corp[rnd.Next(Corp.Length)]}" : $"{Sei[k]} {(rnd.Next(2) == 0 ? "太郎" : "花子")}";
            string kana = corp ? $"ｶﾌﾞｼｷｶﾞｲｼｬ{SeiKana[k]}" : SeiKana[k];
            string zip = $"{rnd.Next(100, 999)}-{rnd.Next(0, 9999):0000}";
            string addr = $"{Pref[rnd.Next(Pref.Length)]}{rnd.Next(1, 9)}-{rnd.Next(1, 30)}-{rnd.Next(1, 20)}";
            if (rnd.Next(50) == 0) addr = "　" + addr + " ";  // 前後の空白
            string tel = $"0{rnd.Next(3, 99)}-{rnd.Next(100, 9999)}-{rnd.Next(1000, 9999)}";
            if (rnd.Next(10) == 0) tel = JapaneseText.ToFullWidthAlnum(tel);  // 全角で入力された電話番号
            string kubun = new[] { "01", "02", "03", "09" }[rnd.Next(4)];
            decimal limit = rnd.Next(0, 300) * 10000m;
            string limitText = limit.ToString("#,##0", CultureInfo.InvariantCulture);
            var reg = new DateTime(2005, 4, 1).AddDays(rnd.Next(0, 7000));
            string last = rnd.Next(8) == 0 ? "" : reg.AddDays(rnd.Next(0, 1500)).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
            var birth = new DateTime(1950, 1, 1).AddDays(rnd.Next(0, 18000));
            string wareki = DateParsing.ToWareki(birth);
            string del = rnd.Next(20) == 0 ? "1" : "0";
            string note = rnd.Next(12) switch
            {
                0 => "請求書は月末締め、翌月末払い",
                1 => "担当変更あり\r\n（2024年4月～）",
                2 => "①本社 ②支店 に分けて納品",
                3 => "\"至急\"扱い",
                _ => "",
            };
            var fields = new[] { i.ToString("000000"), name, kana, zip, addr, tel, kubun, limitText, reg.ToString("yyyyMMdd"), last, wareki, del, note };
            // 30件に1件は列数が足りない壊れた行を混ぜる
            if (i % 997 == 0) fields = fields[..10];
            w.WriteLine(string.Join(",", fields.Select(CsvField)));
        }
        return new Generated(path, count, "顧客マスタ（Shift_JIS・CSV）", new SourceOptions { Encoding = TextEncodings.Auto, Delimiter = ",", HasHeader = true });
    }

    /// <summary>受注明細（UTF-8・TSV・大量行）。</summary>
    public static Generated Orders(string path, int count, int customers, Random rnd)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
        w.NewLine = "\n";
        w.WriteLine("受注番号\t行番号\t受注日\t顧客CD\t商品CD\t数量\t単価\t金額\t税区分\t納品予定日");
        int orderNo = 100000;
        int line = 0;
        var day = new DateTime(2023, 4, 1);
        for (int i = 1; i <= count; i++)
        {
            if (line == 0 || rnd.Next(4) == 0)
            {
                orderNo++;
                line = 0;
                if (rnd.Next(30) == 0) day = day.AddDays(1);
            }
            line++;
            int qty = rnd.Next(1, 50);
            int price = rnd.Next(1, 500) * 100;
            string due = rnd.Next(5) == 0 ? "" : day.AddDays(rnd.Next(3, 30)).ToString("yyyy-MM-dd");
            w.WriteLine(string.Join('\t', $"A{orderNo:0000000}", line, day.ToString("yyyy/MM/dd"), rnd.Next(1, customers + 1).ToString("000000"),
                $"P{rnd.Next(1, 300):00000}", qty, price, qty * price, rnd.Next(10) == 0 ? "2" : "1", due));
        }
        return new Generated(path, count, "受注明細（UTF-8・TSV）", new SourceOptions { Encoding = TextEncodings.Auto, Delimiter = "\t", HasHeader = true });
    }

    /// <summary>商品マスタ（Shift_JIS・固定長・改行あり）。レイアウト: 商品CD 6 / 商品名 30 / 単価 9(右寄せゼロ埋め) / 区分 2 / 登録日 8。</summary>
    public static Generated Products(string path, Random rnd)
    {
        var enc = TextEncodings.Get(TextEncodings.ShiftJis);
        string[] items = ["ボールペン黒", "ｺﾋﾟｰ用紙A4", "ファイル（Ａ４）", "ステープラー", "電卓　１２桁", "付箋ﾉｰﾄ", "ホワイトボードマーカー", "クリアファイル10枚組", "ＯＡタップ", "ＬＡＮケーブル３ｍ"];
        using var fs = new FileStream(path, FileMode.Create);
        for (int i = 1; i <= 300; i++)
        {
            string name = items[rnd.Next(items.Length)] + (i % 7 == 0 ? "（特注）" : "");
            var sb = new StringBuilder();
            sb.Append($"P{i:00000}");
            sb.Append(PadBytes(name, 30, enc));
            sb.Append((rnd.Next(1, 5000) * 10).ToString("000000000"));
            sb.Append(new[] { "01", "02", "03" }[rnd.Next(3)]);
            sb.Append(new DateTime(2010, 1, 1).AddDays(rnd.Next(0, 5000)).ToString("yyyyMMdd"));
            var bytes = enc.GetBytes(sb.ToString() + "\r\n");
            fs.Write(bytes);
        }
        var opt = new SourceOptions
        {
            Format = SourceFormat.FixedWidth,
            Encoding = TextEncodings.ShiftJis,
            HasHeader = false,
            FixedFields =
            [
                new() { Name = "商品CD", Start = 1, Length = 6 },
                new() { Name = "商品名", Start = 7, Length = 30 },
                new() { Name = "単価", Start = 37, Length = 9 },
                new() { Name = "商品区分", Start = 46, Length = 2 },
                new() { Name = "登録日", Start = 48, Length = 8 },
            ],
        };
        return new Generated(path, 300, "商品マスタ（Shift_JIS・固定長）", opt);
    }

    private static string PadBytes(string s, int bytes, Encoding enc)
    {
        while (enc.GetByteCount(s) > bytes) s = s[..^1];
        return s + new string(' ', bytes - enc.GetByteCount(s));
    }

    private static string CsvField(string s) =>
        s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r') || s.StartsWith(' ') || s.StartsWith('　') || s.EndsWith(' ')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
}
