using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public class TestForm : Form
{
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int[] pixels = new int[100 * 100];
        // fill top 50 rows with red, bottom 50 with blue
        for(int y=0;y<50;y++)
            for(int x=0;x<100;x++)
                pixels[y*100+x] = 0x00FF0000;
        for(int y=50;y<100;y++)
            for(int x=0;x<100;x++)
                pixels[y*100+x] = 0x000000FF;

        GCHandle pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = 100, biHeight = -100, biPlanes = 1, biBitCount = 32, biCompression = 0 };
        IntPtr hdc = e.Graphics.GetHdc();
        // try to draw the bottom 50 rows (blue) to x=0, y=0.
        // if ySrc is from top, ySrc=50.
        StretchDIBits(hdc, 0, 0, 100, 50, 0, 50, 100, 50, pin.AddrOfPinnedObject(), ref bmi, 0, 0x00CC0020);
        e.Graphics.ReleaseHdc(hdc);
        pin.Free();
    }
    
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    
    [DllImport("gdi32.dll")]
    static extern int StretchDIBits(IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight, int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr lpBits, ref BITMAPINFOHEADER lpbmi, uint iUsage, uint rop);
}

class Program { [STAThread] static void Main() { var f = new TestForm(); f.ShowDialog(); } }

