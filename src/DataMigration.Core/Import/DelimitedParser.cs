using System.Text;

namespace DataMigration.Core.Import;

/// <summary>
/// RFC 4180 準拠の区切りテキスト解析（ストリーム逐次読み）。
/// 囲み内の改行・区切り文字、"" による囲み文字のエスケープに対応する。
/// 実データの崩れにも寛容で、囲まれていない項目の途中に現れた " は文字として扱う。
/// </summary>
public sealed class DelimitedParser
{
    private readonly TextReader _reader;
    private readonly char _delimiter;
    private readonly char? _quote;
    private readonly char[] _buf = new char[64 * 1024];
    private int _pos;
    private int _len;
    private long _line = 1;
    private readonly StringBuilder _field = new();
    private readonly List<string> _fields = [];

    public DelimitedParser(TextReader reader, char delimiter, char? quote)
    {
        _reader = reader;
        _delimiter = delimiter;
        _quote = quote;
    }

    /// <summary>直前に読んだレコードが始まった物理行番号（1始まり）。</summary>
    public long RecordStartLine { get; private set; }

    /// <summary>直前のレコードで囲みが閉じないままファイル末尾に達した。</summary>
    public bool LastRecordUnterminatedQuote { get; private set; }

    private int Peek()
    {
        if (_pos >= _len)
        {
            _len = _reader.Read(_buf, 0, _buf.Length);
            _pos = 0;
            if (_len <= 0) return -1;
        }
        return _buf[_pos];
    }

    private int Next()
    {
        int c = Peek();
        if (c >= 0) _pos++;
        return c;
    }

    /// <summary>物理行を1行読み飛ばす（ヘッダー前の表題行用）。囲みは考慮しない。</summary>
    public bool SkipLine()
    {
        int c;
        bool any = false;
        while ((c = Next()) >= 0)
        {
            any = true;
            if (c == '\n') { _line++; return true; }
            if (c == '\r')
            {
                if (Peek() == '\n') Next();
                _line++;
                return true;
            }
        }
        return any;
    }

    /// <summary>次のレコードを読む。空行は読み飛ばす。ファイル末尾なら null。</summary>
    public string[]? ReadRecord()
    {
        while (true)
        {
            var rec = ReadRaw(out bool blank);
            if (rec == null) return null;
            if (!blank) return rec;
        }
    }

    private string[]? ReadRaw(out bool blank)
    {
        blank = false;
        _fields.Clear();
        _field.Clear();
        LastRecordUnterminatedQuote = false;
        RecordStartLine = _line;

        int c = Peek();
        if (c < 0) return null;

        bool inQuotes = false;
        bool fieldWasQuoted = false;
        bool fieldStarted = false;

        while (true)
        {
            c = Next();
            if (c < 0)
            {
                if (inQuotes) LastRecordUnterminatedQuote = true;
                break;
            }
            char ch = (char)c;

            if (inQuotes)
            {
                if (_quote.HasValue && ch == _quote.Value)
                {
                    if (Peek() == _quote.Value)
                    {
                        _field.Append(ch);
                        Next();
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\n') _line++;
                    else if (ch == '\r' && Peek() != '\n') _line++;
                    _field.Append(ch);
                }
                continue;
            }

            if (ch == _delimiter)
            {
                _fields.Add(_field.ToString());
                _field.Clear();
                fieldWasQuoted = false;
                fieldStarted = true;
                continue;
            }
            if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && Peek() == '\n') Next();
                _line++;
                break;
            }
            if (_quote.HasValue && ch == _quote.Value && _field.Length == 0 && !fieldWasQuoted)
            {
                inQuotes = true;
                fieldWasQuoted = true;
                fieldStarted = true;
                continue;
            }
            _field.Append(ch);
            fieldStarted = true;
        }

        if (!fieldStarted && _fields.Count == 0 && _field.Length == 0)
        {
            blank = true;
            return [];
        }
        _fields.Add(_field.ToString());
        return [.. _fields];
    }
}
