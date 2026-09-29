using System.Data;
using DataMigration.Core.Text;

namespace DataMigration.Core.Import;

/// <summary>
/// RecordSource を SqlBulkCopy に流し込むための IDataReader。
/// 列の並びは [_RowNo, _SrcLine, 元の列...]。全件をメモリに載せずに流す。
/// </summary>
internal sealed class RecordDataReader : IDataReader
{
    private readonly RecordSource _src;
    private readonly long _rowNoStart;
    private readonly Action<long, string, string?> _onIssue;
    private readonly CancellationToken _ct;
    private long _rowNo;

    public RecordDataReader(RecordSource src, long rowNoStart, Action<long, string, string?> onIssue, CancellationToken ct)
    {
        _src = src;
        _rowNoStart = rowNoStart;
        _onIssue = onIssue;
        _ct = ct;
    }

    public long RowsRead => _rowNo;

    public int FieldCount => _src.ColumnNames.Count + 2;

    public bool Read()
    {
        _ct.ThrowIfCancellationRequested();
        if (!_src.Read()) return false;
        _rowNo++;
        if (_src.Issue != null) _onIssue(_src.LineNumber, _src.Issue, _src.IssueRaw);
        return true;
    }

    public object GetValue(int i) => i switch
    {
        0 => _rowNoStart + _rowNo,
        1 => _src.LineNumber,
        _ => (object?)_src.Current[i - 2] ?? DBNull.Value,
    };

    public string GetName(int i) => i switch
    {
        0 => ColumnNames.RowNo,
        1 => ColumnNames.SourceLine,
        _ => _src.ColumnNames[i - 2],
    };

    public int GetOrdinal(string name)
    {
        for (int i = 0; i < FieldCount; i++)
        {
            if (string.Equals(GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    public Type GetFieldType(int i) => i < 2 ? typeof(long) : typeof(string);
    public bool IsDBNull(int i) => i >= 2 && _src.Current[i - 2] == null;
    public string GetString(int i) => (string)GetValue(i);
    public long GetInt64(int i) => (long)GetValue(i);
    public int GetValues(object[] values)
    {
        int n = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < n; i++) values[i] = GetValue(i);
        return n;
    }

    public object this[int i] => GetValue(i);
    public object this[string name] => GetValue(GetOrdinal(name));
    public int Depth => 0;
    public bool IsClosed => false;
    public int RecordsAffected => -1;
    public void Close() { }
    public void Dispose() { }
    public bool NextResult() => false;
    public DataTable? GetSchemaTable() => null;
    public string GetDataTypeName(int i) => GetFieldType(i).Name;

    public bool GetBoolean(int i) => throw new NotSupportedException();
    public byte GetByte(int i) => throw new NotSupportedException();
    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
    public char GetChar(int i) => throw new NotSupportedException();
    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
    public IDataReader GetData(int i) => throw new NotSupportedException();
    public DateTime GetDateTime(int i) => throw new NotSupportedException();
    public decimal GetDecimal(int i) => throw new NotSupportedException();
    public double GetDouble(int i) => throw new NotSupportedException();
    public float GetFloat(int i) => throw new NotSupportedException();
    public Guid GetGuid(int i) => throw new NotSupportedException();
    public short GetInt16(int i) => throw new NotSupportedException();
    public int GetInt32(int i) => throw new NotSupportedException();
}
