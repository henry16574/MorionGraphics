namespace Morion.Graphics.Imaging;

public static partial class PngCodec
{
    [ThreadStatic]
    private static ReusableReadStream? t_readStream;

    private sealed class ReusableReadStream : Stream
    {
        private byte[] _buffer = [];
        private int _pos;
        private int _length;

        public static ReusableReadStream Rent(byte[] buffer, int length)
        {
            ReusableReadStream s = t_readStream ?? new ReusableReadStream();
            t_readStream = null;
            s.Reset(buffer, length);
            return s;
        }

        private void Reset(byte[] buffer, int length)
        {
            _buffer = buffer;
            _pos = 0;
            _length = length;
        }

        private void ClearBuffer()
        {
            _buffer = [];
            _pos = 0;
            _length = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, _length - _pos);
            if (n <= 0) return 0;
            _buffer.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                ClearBuffer();
                t_readStream ??= this;
            }
        }
    }
}
