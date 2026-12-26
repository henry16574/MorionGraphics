using Morion.Graphics.Drawing;
using Morion.Graphics.Typography;
using Morion.Graphics.Views;

namespace Morion.Graphics.DesktopSample;

internal sealed class DemoCanvasScene(string frameworkName)
{
    private PointF _pointer = new(240f, 180f);
    private PointF _rippleCenter = new(240f, 180f);
    private float _rippleAge = 99f;
    private float _zoom = 1f;
    private float _timeSec;

    public float Zoom => _zoom;
    public PointF Pointer => _pointer;

    public void OnTick(MorionFrameTick tick)
    {
        float dt = (float)Math.Clamp(tick.Delta.TotalSeconds, 0.0, 0.1);
        _timeSec = (float)tick.Elapsed.TotalSeconds;
        _rippleAge += dt * 2.4f;
    }

    public void OnPointerMove(MorionPointerEvent e) => _pointer = e.LogicalPosition;

    public void OnPointerPress(MorionPointerEvent e)
    {
        _pointer = _rippleCenter = e.LogicalPosition;
        _rippleAge = 0f;
    }

    public void SetPointerAndRipple(PointF logicalPoint, bool triggerRipple)
    {
        _pointer = logicalPoint;
        if (triggerRipple)
        {
            _rippleCenter = logicalPoint;
            _rippleAge = 0f;
        }
    }

    public void SetZoom(float zoom) =>
        _zoom = Math.Clamp(zoom, 0.5f, 2.5f);

    public void OnWheel(MorionPointerEvent e) =>
        _zoom = Math.Clamp(_zoom + (e.WheelDelta > 0 ? 0.1f : -0.1f), 0.5f, 2.5f);

    public void Render(FrameCanvas c, float logicalW, float logicalH, bool useHw, float dpi, long frames)
    {
        c.Clear(Color.Rgb(14, 20, 34));
        float cx = logicalW * 0.5f, cy = (logicalH * 0.5f) + 22f;
        float baseR = MathF.Min(logicalW, logicalH) * 0.24f * _zoom;

        for (int i = 0; i < 6; i++)
        {
            float ang = _timeSec * (0.9f + (i * 0.12f)) + (i * 1.0472f);
            float ox = cx + (MathF.Cos(ang) * baseR);
            float oy = cy + (MathF.Sin(ang * 1.2f) * baseR * 0.72f);
            byte r = (byte)(70 + (i * 30)), g = (byte)(190 - (i * 15)), b = (byte)(255 - (i * 18));
            c.FillCircle(new PointF(ox, oy), 18f * _zoom, Color.Rgba(r, g, b, 210));
        }

        c.FillCircle(_pointer, 10f, Color.Rgba(56, 224, 255, 190));
        if (_rippleAge < 1.5f)
        {
            byte a = (byte)Math.Clamp((int)((1.5f - _rippleAge) * 160f), 0, 240);
            c.FillCircle(_rippleCenter, 14f + (_rippleAge * 68f), Color.Rgba(120, 240, 255, a));
        }

        c.FillGlass(new RectF(16f, 14f, MathF.Max(260f, logicalW - 32f), 58f), 12f, GlassStyle.VistaDefault);
        c.DrawSvgPath("M 16 2 L 30 16 L 16 30 L 2 16 Z", new RectF(28f, 26f, 32f, 32f), 32f, 32f, Color.Rgb(72, 224, 255), strokeWidth: 2.2f);
        string mode = useHw ? "GPU Direct2D" : "CPU Software";
        c.DrawText($"Morion.Graphics {frameworkName}  |  {mode}  |  DPI {dpi:F2}x  |  Zoom {_zoom:F1}x",
            new RectF(72f, 21f, MathF.Max(200f, logicalW - 96f), 24f), new TextStyle("Segoe UI", 15f, Color.White, Weight: 700));
        c.DrawText($"Frames: {frames}  |  Logical Cursor: ({_pointer.X:F1}, {_pointer.Y:F1})  |  點擊產生水波紋、滾輪縮放、工具列可載入 10/16-bit 影像",
            new RectF(72f, 45f, MathF.Max(200f, logicalW - 96f), 18f), new TextStyle("Segoe UI", 11.5f, Color.Rgb(180, 218, 255)));
    }
}
