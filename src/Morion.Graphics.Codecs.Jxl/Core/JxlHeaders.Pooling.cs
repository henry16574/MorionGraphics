namespace Morion.Graphics.Codecs.Jxl.Core;

internal sealed partial class JxlFrameHeader
{
    [ThreadStatic]
    private static JxlFrameHeader? t_pooled;

    private static JxlFrameHeader RentOrNew(JxlSizeHeader imgSize, int ecCount)
    {
        JxlFrameHeader fh = t_pooled ?? new JxlFrameHeader();
        t_pooled = null;
        fh.AllDefault = false;
        fh.FrameType = JxlFrameType.RegularFrame;
        fh.Encoding = JxlFrameEncoding.VarDct;
        fh.Flags = 0;
        fh.DoYCbCr = false;
        fh.JpegUpsampling = DefaultZero3;
        fh.Upsampling = 1;
        fh.EcUpsampling = ecCount == 0 ? [] : new int[ecCount];
        if (ecCount > 0) Array.Fill(fh.EcUpsampling, 1);
        fh.GroupSizeShift = 1;
        fh.XqmScale = 2;
        fh.BqmScale = 2;
        fh.NumPasses = 1;
        fh.NumDs = 0;
        fh.Shift = [];
        fh.Downsample = [];
        fh.LastPass = [];
        fh.LfLevel = 0;
        fh.HaveCrop = false;
        fh.CropX0 = 0;
        fh.CropY0 = 0;
        fh.FrameWidth = imgSize.Width;
        fh.FrameHeight = imgSize.Height;
        fh.BlendingInfo = JxlBlendingInfo.DefaultReplace;
        fh.EcBlendingInfo = ecCount == 0 ? [] : new JxlBlendingInfo[ecCount];
        fh.Duration = 0;
        fh.Timecode = 0;
        fh.IsLast = true;
        fh.SaveAsReference = 0;
        fh.SaveBeforeColorTransform = false;
        fh.Name = string.Empty;
        fh.RestorationFilter = JxlRestorationFilter.DefaultVarDct;
        fh.Extensions = 0;
        return fh;
    }
    public void ReleasePooled() => t_pooled ??= this;
}

internal partial struct JxlToc
{
    [ThreadStatic]
    private static int[]? t_singleSizes;

    private static int[] RentSingleSizeArray()
    {
        int[] arr = t_singleSizes ?? new int[1];
        t_singleSizes = null;
        return arr;
    }

    private static void ReturnSingleSizeArray(int[] arr)
    {
        if (arr.Length == 1) t_singleSizes ??= arr;
    }

    public void ReleasePooled()
    {
        if (_pooledSingle && Sizes is { Length: 1 })
        {
            t_singleSizes ??= Sizes;
            Sizes = [];
            _pooledSingle = false;
        }
    }
}
