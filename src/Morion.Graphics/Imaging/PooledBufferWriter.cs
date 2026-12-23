using System.Buffers;

namespace Morion.Graphics.Imaging;

/// <summary>以 <see cref="ArrayPool{T}"/> 實作的零擴容堆積浪費緩衝區寫入器。</summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;
    private bool _disposed;

    public PooledBufferWriter(int initialCapacity = 4096)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));
    }

    public int WrittenCount => _written;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);
    public ArraySegment<byte> WrittenSegment => new(_buffer, 0, _written);

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _written = 0;
    }

    public void Advance(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count < 0 || (long)_written + count > _buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public byte[] ToArray()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] result = GC.AllocateUninitializedArray<byte>(_written);
        _buffer.AsSpan(0, _written).CopyTo(result);
        return result;
    }

    private void EnsureCapacity(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int need = Math.Max(1, sizeHint);
        long required = (long)_written + need;
        if (required > int.MaxValue)
            throw new InvalidOperationException($"PooledBufferWriter capacity overflow ({required}).");
        if (required <= _buffer.Length) return;
        int nextCap = (int)Math.Min(int.MaxValue, Math.Max((long)_buffer.Length * 2L, required));
        byte[] grown = ArrayPool<byte>.Shared.Rent(nextCap);
        _buffer.AsSpan(0, _written).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = grown;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
        _written = 0;
    }
}

/// <summary>包裝 <see cref="PooledBufferWriter"/> 的唯寫串流，供 <c>ZLibStream</c> 與編碼器重用池化緩衝區。</summary>
internal sealed class PooledWriteStream : Stream
{
    private readonly PooledBufferWriter _writer;
    private readonly bool _ownsWriter;
    private bool _disposed;

    public PooledWriteStream(int initialCapacity = 4096)
    {
        _writer = new PooledBufferWriter(initialCapacity);
        _ownsWriter = true;
    }

    public PooledWriteStream(PooledBufferWriter writer)
    {
        _writer = writer;
        _ownsWriter = false;
    }

    public PooledBufferWriter UnderlyingWriter => _writer;
    public ReadOnlySpan<byte> WrittenSpan => _writer.WrittenSpan;
    public int WrittenLength => _writer.WrittenCount;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _writer.WrittenCount;
    public override long Position
    {
        get => _writer.WrittenCount;
        set => throw new NotSupportedException();
    }

    public byte[] ToArray() => _writer.ToArray();

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty) return;
        Span<byte> dst = _writer.GetSpan(buffer.Length);
        buffer.CopyTo(dst);
        _writer.Advance(buffer.Length);
    }

    public override void WriteByte(byte value)
    {
        Span<byte> dst = _writer.GetSpan(1);
        dst[0] = value;
        _writer.Advance(1);
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && _ownsWriter)
            {
                _writer.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
