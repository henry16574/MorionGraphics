using System.Runtime.CompilerServices;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLossyVp8Decoder
{
    /// <summary>
    /// 後處理管線：在另一條執行緒上依 RFC 6386 §15 的相依順序進行迴圈濾波與 YCbCr→RGBA 轉換，
    /// 與主執行緒的熵解碼＋重建（第 r+2 列）平行重疊執行。
    /// 濾波第 r 列只會修改第 r 列與第 r-1 列下緣像素，而重建第 r+2 列僅讀寫第 r+1／r+2 列，兩者互不相交。
    /// </summary>
    private sealed class PostProcessPipeline
    {
        private readonly byte[] _planes;
        private readonly int _yLen;
        private readonly int _cLen;
        private readonly int _yStride;
        private readonly int _cStride;
        private readonly int _width;
        private readonly int _height;
        private readonly int _mbW;
        private readonly int _mbH;
        private readonly byte[] _rgba;
        private readonly WebPLossyVp8MacroblockFilterInfo[] _infos;
        private readonly WebPLossyVp8LoopFilter.PreparedLoopFilter _lf;
        private int _decodedRows;
        private volatile bool _cancelled;
        private Task _completion = Task.CompletedTask;

        public PostProcessPipeline(
            byte[] planes, int yLen, int cLen, int yStride, int cStride,
            int width, int height, int mbW, int mbH, byte[] rgba,
            WebPLossyVp8MacroblockFilterInfo[] infos, in WebPLossyVp8LoopFilter.PreparedLoopFilter lf)
        {
            _planes = planes;
            _yLen = yLen;
            _cLen = cLen;
            _yStride = yStride;
            _cStride = cStride;
            _width = width;
            _height = height;
            _mbW = mbW;
            _mbH = mbH;
            _rgba = rgba;
            _infos = infos;
            _lf = lf;
        }

        public void Start() => _completion = Task.Run(Run);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Publish(int rowsDecoded) => Volatile.Write(ref _decodedRows, rowsDecoded);

        public void Join()
        {
            try
            {
                _completion.GetAwaiter().GetResult();
            }
            finally
            {
                _cancelled = true;
            }
        }

        public void CancelAndWait()
        {
            _cancelled = true;
            try
            {
                _completion.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // 主執行緒已在處理原始例外；此處僅確保像素緩衝區不再被背景執行緒存取。
            }
        }

        private bool WaitForRows(int rows)
        {
            if (Volatile.Read(ref _decodedRows) >= rows) return true;
            var spinner = new SpinWait();
            while (Volatile.Read(ref _decodedRows) < rows)
            {
                if (_cancelled) return false;
                spinner.SpinOnce(-1);
            }
            return true;
        }

        private void Run()
        {
            Span<byte> yPlane = _planes.AsSpan(0, _yLen);
            Span<byte> uPlane = _planes.AsSpan(_yLen, _cLen);
            Span<byte> vPlane = _planes.AsSpan(_yLen + _cLen, _cLen);
            int nextRgbaRow = 0;

            for (int r = 0; r < _mbH - 1; r++)
            {
                if (!WaitForRows(r + 2)) return;
                if (_lf.Enabled)
                {
                    WebPLossyVp8LoopFilter.ApplyRow(
                        in _lf, _infos.AsSpan(r * _mbW, _mbW), _mbW, r, yPlane, _yStride, uPlane, vPlane, _cStride);
                }
                int convEnd = Math.Min(_height, (16 * r) + 8);
                ConvertVp8Yuv420RowsToRgba(nextRgbaRow, convEnd, _width, _height, yPlane, _yStride, uPlane, _cStride, vPlane, _cStride, _rgba, hasTailPadding: true);
                nextRgbaRow = convEnd;
            }

            if (!WaitForRows(_mbH)) return;
            if (_lf.Enabled)
            {
                WebPLossyVp8LoopFilter.ApplyRow(
                    in _lf, _infos.AsSpan((_mbH - 1) * _mbW, _mbW), _mbW, _mbH - 1, yPlane, _yStride, uPlane, vPlane, _cStride);
            }
            ConvertVp8Yuv420RowsToRgba(nextRgbaRow, _height, _width, _height, yPlane, _yStride, uPlane, _cStride, vPlane, _cStride, _rgba, hasTailPadding: true);
        }
    }
}
