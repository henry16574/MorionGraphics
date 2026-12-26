using System.Windows;
using System.Windows.Input;
using Morion.Graphics.Views;

namespace Morion.Graphics.Views.WindowsDesktop;

public sealed partial class MorionWpfView
{
    public event Action<MorionPointerEvent>? PointerPressedLogical;
    public event Action<MorionPointerEvent>? PointerMovedLogical;
    public event Action<MorionPointerEvent>? PointerReleasedLogical;
    public event Action<MorionPointerEvent>? PointerWheelLogical;

    protected override void OnMouseDown(MouseButtonEventArgs e) { base.OnMouseDown(e); PointerPressedLogical?.Invoke(MakePtr(e, 0, e.ChangedButton)); }
    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e) { base.OnMouseMove(e); PointerMovedLogical?.Invoke(MakePtr(e, 0, null)); }
    protected override void OnMouseUp(MouseButtonEventArgs e) { base.OnMouseUp(e); PointerReleasedLogical?.Invoke(MakePtr(e, 0, e.ChangedButton)); }
    protected override void OnMouseWheel(MouseWheelEventArgs e) { base.OnMouseWheel(e); PointerWheelLogical?.Invoke(MakePtr(e, e.Delta, null)); }

    private MorionPointerEvent MakePtr(System.Windows.Input.MouseEventArgs e, int wheel, MouseButton? changed)
    {
        System.Windows.Point p = e.GetPosition(this); float s = DpiScale;
        var b = (e.LeftButton == MouseButtonState.Pressed ? MorionPointerButtons.Left : 0) |
                (e.RightButton == MouseButtonState.Pressed ? MorionPointerButtons.Right : 0) |
                (e.MiddleButton == MouseButtonState.Pressed ? MorionPointerButtons.Middle : 0) |
                (e.XButton1 == MouseButtonState.Pressed ? MorionPointerButtons.XButton1 : 0) |
                (e.XButton2 == MouseButtonState.Pressed ? MorionPointerButtons.XButton2 : 0);
        if (changed.HasValue)
        {
            b |= changed.Value switch
            {
                MouseButton.Left => MorionPointerButtons.Left,
                MouseButton.Right => MorionPointerButtons.Right,
                MouseButton.Middle => MorionPointerButtons.Middle,
                MouseButton.XButton1 => MorionPointerButtons.XButton1,
                MouseButton.XButton2 => MorionPointerButtons.XButton2,
                _ => MorionPointerButtons.None
            };
        }
        ModifierKeys mk = Keyboard.Modifiers;
        var m = ((mk & ModifierKeys.Shift) != 0 ? MorionKeyModifiers.Shift : 0) | ((mk & ModifierKeys.Control) != 0 ? MorionKeyModifiers.Control : 0) | ((mk & ModifierKeys.Alt) != 0 ? MorionKeyModifiers.Alt : 0);
        return new MorionPointerEvent(new PointF((float)p.X, (float)p.Y), new PointF((float)p.X * s, (float)p.Y * s), s, b, m, wheel);
    }
}
