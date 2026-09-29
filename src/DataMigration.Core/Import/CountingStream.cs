using System.Security.Cryptography;

namespace DataMigration.Core.Import;

/// <summary>
/// 読んだバイト数を数え、同時に SHA-256 を計算する読み取り専用ストリーム。
/// 大容量ファイルを2回読まずに「取り込んだファイルのハッシュ」を履歴へ残すために使う。
/// </summary>
public sealed class CountingStream : Stream
{
    private readonly Stream _inner;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _read;
    private string? _hex;

    public CountingStream(Stream inner)
    {
        _inner = inner;
        TotalLength = inner.CanSeek ? inner.Length : -1;
    }

    public long BytesRead => Interlocked.Read(ref _read);
    public long TotalLength { get; }

    public double Progress => TotalLength > 0 ? Math.Min(1.0, (double)BytesRead / TotalLength) : 0;

    /// <summary>最後まで読み終えた後のハッシュ（16進小文字）。</summary>
    public string HashHex => _hex ??= Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = _inner.Read(buffer);
        if (n > 0)
        {
            _hash.AppendData(buffer[..n]);
            Interlocked.Add(ref _read, n);
        }
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => TotalLength;
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
            _hash.Dispose();
        }
        base.Dispose(disposing);
    }
}
