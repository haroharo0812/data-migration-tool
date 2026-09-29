using System.Text;
using DataMigration.Core.Text;

namespace DataMigration.Core.Import;

/// <summary>
/// ファイルを1レコードずつ読む共通の入口（区切り・固定長）。
/// 列数はヘッダー（固定長は項目定義）で決まり、過不足のある行は Issue に理由を入れて返す。
/// </summary>
public sealed class RecordSource : IDisposable
{
    private readonly CountingStream _stream;
    private readonly SourceOptions _options;
    private readonly DelimitedParser? _parser;
    private readonly Stream? _raw;
    private readonly Encoding _encoding;
    private string[]? _pending;
    private long _pendingLine;
    private readonly byte[] _lineBuf = new byte[64 * 1024];
    private byte[] _recBuf = new byte[4096];
    private int _bufPos;
    private int _bufLen;
    private long _physicalLine;

    public IReadOnlyList<string> ColumnNames { get; }
    public string EncodingName { get; }
    public long RecordNumber { get; private set; }
    public long LineNumber { get; private set; }
    public string?[] Current { get; private set; } = [];
    /// <summary>直前のレコードの問題（列数不一致など）。問題が無ければ null。</summary>
    public string? Issue { get; private set; }
    /// <summary>問題のあった行の元テキスト（先頭のみ）。</summary>
    public string? IssueRaw { get; private set; }
    public double Progress => _stream.Progress;
    public long BytesRead => _stream.BytesRead;
    public long TotalBytes => _stream.TotalLength;
    public string Sha256 => _stream.HashHex;

    private RecordSource(string path, SourceOptions options)
    {
        _options = options;
        EncodingName = options.Encoding == TextEncodings.Auto ? TextEncodings.Detect(path) : options.Encoding;
        _encoding = TextEncodings.Get(EncodingName);
        _stream = new CountingStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan));

        if (options.Format == SourceFormat.Delimited)
        {
            var sr = new StreamReader(_stream, _encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
            _parser = new DelimitedParser(sr, options.DelimiterChar, options.QuoteChar);
            for (int i = 0; i < options.SkipLines; i++) _parser.SkipLine();

            List<string> names;
            if (options.HasHeader)
            {
                var header = _parser.ReadRecord() ?? [];
                names = ColumnNames_(header);
            }
            else
            {
                _pending = _parser.ReadRecord();
                _pendingLine = _parser.RecordStartLine;
                int n = _pending?.Length ?? 0;
                names = ColumnNames_(Enumerable.Range(1, n).Select(i => $"列{i}"));
            }
            ColumnNames = names;
        }
        else
        {
            if (options.FixedFields.Count == 0) throw new InvalidOperationException("固定長の項目定義がありません。");
            _raw = _stream;
            // BOM 付き UTF-8 を固定長で読むことはまず無いが、あれば読み飛ばす
            for (int i = 0; i < options.SkipLines; i++) ReadRawLine(out _);
            if (options.HasHeader) ReadRawLine(out _);
            ColumnNames = ColumnNames_(options.FixedFields.Select(f => f.Name));
        }
    }

    private static List<string> ColumnNames_(IEnumerable<string> raw) => Text.ColumnNames.MakeUnique(raw);

    public static RecordSource Open(string path, SourceOptions options) => new(path, options);

    public bool Read()
    {
        Issue = null;
        IssueRaw = null;
        return _options.Format == SourceFormat.Delimited ? ReadDelimited() : ReadFixed();
    }

    private bool ReadDelimited()
    {
        string[]? rec;
        if (_pending != null)
        {
            rec = _pending;
            LineNumber = _pendingLine;
            _pending = null;
        }
        else
        {
            rec = _parser!.ReadRecord();
            LineNumber = _parser.RecordStartLine;
        }
        if (rec == null) return false;
        RecordNumber++;

        int n = ColumnNames.Count;
        var values = new string?[n];
        for (int i = 0; i < n && i < rec.Length; i++) values[i] = Normalize(rec[i]);

        if (rec.Length != n)
        {
            Issue = rec.Length < n
                ? $"列数不足（{rec.Length}列／想定{n}列）。不足分は空として取り込みました"
                : $"列数超過（{rec.Length}列／想定{n}列）。超過分は切り捨てました";
            IssueRaw = Truncate(string.Join(_options.DelimiterChar, rec), 1000);
        }
        if (_parser!.LastRecordUnterminatedQuote)
        {
            Issue = (Issue == null ? "" : Issue + "／") + "囲み文字が閉じられていません";
            IssueRaw ??= Truncate(string.Join(_options.DelimiterChar, rec), 1000);
        }
        Current = values;
        return true;
    }

    private bool ReadFixed()
    {
        while (true)
        {
            var bytes = ReadRawLine(out int len);
            if (bytes == null) return false;
            if (len == 0 && _options.RecordLength == 0) continue; // 空行
            RecordNumber++;
            LineNumber = _physicalLine;

            var defs = _options.FixedFields;
            var values = new string?[defs.Count];
            int needed = defs.Max(d => d.Start - 1 + d.Length);
            for (int i = 0; i < defs.Count; i++)
            {
                int start = defs[i].Start - 1;
                int flen = defs[i].Length;
                if (start >= len) { values[i] = Normalize(""); continue; }
                int take = Math.Min(flen, len - start);
                values[i] = Normalize(_encoding.GetString(bytes, start, take));
            }
            if (len < needed)
            {
                Issue = $"レコード長不足（{len}バイト／想定{needed}バイト）";
                IssueRaw = Truncate(_encoding.GetString(bytes, 0, len), 1000);
            }
            Current = values;
            return true;
        }
    }

    /// <summary>固定長の1レコード分のバイト列を返す（改行区切り or 固定バイト数）。</summary>
    private byte[]? ReadRawLine(out int length)
    {
        length = 0;
        if (_options.RecordLength > 0)
        {
            int size = _options.RecordLength;
            if (_recBuf.Length < size) _recBuf = new byte[size];
            int got = 0;
            while (got < size)
            {
                int b = ReadByte();
                if (b < 0) break;
                // 固定長でもレコード末尾に改行が付いているファイルがあるので、先頭の改行は読み飛ばす
                if (got == 0 && (b == '\r' || b == '\n')) continue;
                _recBuf[got++] = (byte)b;
            }
            if (got == 0) return null;
            _physicalLine++;
            length = got;
            return _recBuf;
        }

        int count = 0;
        bool any = false;
        while (true)
        {
            int b = ReadByte();
            if (b < 0) break;
            any = true;
            if (b == '\n') break;
            if (count >= _recBuf.Length) Array.Resize(ref _recBuf, _recBuf.Length * 2);
            _recBuf[count++] = (byte)b;
        }
        if (!any) return null;
        _physicalLine++;
        if (count > 0 && _recBuf[count - 1] == '\r') count--;
        // UTF-8 BOM
        if (_physicalLine == 1 && count >= 3 && _recBuf[0] == 0xEF && _recBuf[1] == 0xBB && _recBuf[2] == 0xBF)
        {
            Buffer.BlockCopy(_recBuf, 3, _recBuf, 0, count - 3);
            count -= 3;
        }
        length = count;
        return _recBuf;
    }

    private int ReadByte()
    {
        if (_bufPos >= _bufLen)
        {
            _bufLen = _raw!.Read(_lineBuf, 0, _lineBuf.Length);
            _bufPos = 0;
            if (_bufLen <= 0) return -1;
        }
        return _lineBuf[_bufPos++];
    }

    private string? Normalize(string s)
    {
        if (_options.TrimValues) s = s.Trim();
        else if (_options.Format == SourceFormat.FixedWidth) s = s.TrimEnd(' ');
        if (_options.EmptyAsNull && s.Length == 0) return null;
        return s;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>先頭 maxRows 件を読んでプレビュー用に返す。</summary>
    public static (IReadOnlyList<string> Columns, List<string?[]> Rows, string Encoding, List<string> Issues) Preview(string path, SourceOptions options, int maxRows = 100)
    {
        using var src = Open(path, options);
        var rows = new List<string?[]>();
        var issues = new List<string>();
        while (rows.Count < maxRows && src.Read())
        {
            rows.Add(src.Current);
            if (src.Issue != null) issues.Add($"{src.LineNumber}行目: {src.Issue}");
        }
        return (src.ColumnNames, rows, src.EncodingName, issues);
    }

    public void Dispose()
    {
        _stream.Dispose();
    }
}
