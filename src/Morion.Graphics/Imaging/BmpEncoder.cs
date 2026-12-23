using System.Buffers.Binary;

namespace Morion.Graphics.Imaging;

/// <summary>純託管零相依 BMP 編碼器（輸出標準 32-bit BGRA BI_RGB BMP）。</summary>
public static class BmpEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(width));
        long pixelBytesLong = (long)width * height * 4L;
        if (pixelBytesLong + 54L > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), "BMP file size exceeds 2 GiB.");
        if (rgba.Length < pixelBytesLong) throw new ArgumentException("RGBA buffer too small.", nameof(rgba));

        int pixelBytes = (int)pixelBytesLong;
        int fileSize = checked(54 + pixelBytes);
        byte[] bmp = new byte[fileSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), -height); // Top-down
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 32);

        for (int i = 0; i < pixelBytes; i += 4)
        {
            int dst = 54 + i;
            bmp[dst] = rgba[i + 2];     // B
            bmp[dst + 1] = rgba[i + 1]; // G
            bmp[dst + 2] = rgba[i];     // R
            bmp[dst + 3] = rgba[i + 3]; // A
        }
        return bmp;
    }
}
