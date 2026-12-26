using System.Windows.Forms;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

public sealed partial class MorionWinFormsView
{
    public event Action<MorionPointerEvent>? PointerPressedLogical;
    public event Action<MorionPointerEvent>? PointerMovedLogical;
    public event Action<MorionPointerEvent>? PointerReleasedLogical;
    public event Action<MorionPointerEvent>? PointerWheelLogical;

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); PointerPressedLogical?.Invoke(MakePtr(e)); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); PointerMovedLogical?.Invoke(MakePtr(e)); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); PointerReleasedLogical?.Invoke(MakePtr(e)); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); PointerWheelLogical?.Invoke(MakePtr(e)); }

    private MorionPointerEvent MakePtr(MouseEventArgs e)
    {
        float s = MathF.Max(0.25f, DpiScale);
        MouseButtons mb = e.Button | MouseButtons;
        var b = ((mb & MouseButtons.Left) != 0 ? MorionPointerButtons.Left : 0) |
                ((mb & MouseButtons.Right) != 0 ? MorionPointerButtons.Right : 0) |
                ((mb & MouseButtons.Middle) != 0 ? MorionPointerButtons.Middle : 0) |
                ((mb & MouseButtons.XButton1) != 0 ? MorionPointerButtons.XButton1 : 0) |
                ((mb & MouseButtons.XButton2) != 0 ? MorionPointerButtons.XButton2 : 0);
        Keys mk = ModifierKeys;
        var m = ((mk & Keys.Shift) != 0 ? MorionKeyModifiers.Shift : 0) | ((mk & Keys.Control) != 0 ? MorionKeyModifiers.Control : 0) | ((mk & Keys.Alt) != 0 ? MorionKeyModifiers.Alt : 0);
        return new MorionPointerEvent(new PointF(e.X / s, e.Y / s), new PointF(e.X, e.Y), s, b, m, e.Delta);
    }
}
