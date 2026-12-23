using System.Windows;
using System.Windows.Input;
using Macad.Interaction;
using Macad.Interaction.Panels;

namespace RobotSimulator.Services;

/// <summary>项目约定的只读视口鼠标手势：左键拖动旋转、右键拖动平移、滚轮缩放，去掉框选与选择。</summary>
public sealed class RobotViewportMouseControl : IViewportMouseControl
{
    const double DegreesPerPixel = 1.0 / 6.0;

    readonly Action<bool>? _onPointerInteraction;
    readonly Action<double, double>? _onOrbitRotate;
    ViewportController? _viewportController;
    Point? _lastRotatePosition;
    bool _wasPressed;

    /// <summary>创建用于默认交互测试的空鼠标控制器实例。</summary>
    public RobotViewportMouseControl() { }

    /// <summary>创建带交互通知与自定义 Z-up 环绕旋转回调的鼠标控制器。</summary>
    internal RobotViewportMouseControl(Action<bool> onPointerInteraction, Action<double, double>? onOrbitRotate = null)
    {
        _onPointerInteraction = onPointerInteraction ?? throw new ArgumentNullException(nameof(onPointerInteraction));
        _onOrbitRotate = onOrbitRotate;
    }

    /// <summary>由 <see cref="ViewportPanel"/> 在视图控制器就绪或更换时注入。</summary>
    public ViewportController ViewportController { set => _viewportController = value; }

    /// <summary>处理鼠标移动：左键拖拽绕中心旋转，右键平移，同时维护按键状态。</summary>
    public void MouseMove(Point pos, MouseDevice mouseDevice, ModifierKeys modifierKeys)
    {
        var pressed = HasActiveMouseButton(mouseDevice);
        if (pressed || _wasPressed)
        {
            _wasPressed = pressed;
            _onPointerInteraction?.Invoke(pressed);
        }

        if (mouseDevice?.LeftButton == MouseButtonState.Pressed && _onOrbitRotate is not null)
        {
            if (_lastRotatePosition is { } prev)
            {
                double yaw = (prev.X - pos.X) * DegreesPerPixel, pitch = (prev.Y - pos.Y) * DegreesPerPixel;
                if (Math.Abs(yaw) > 1e-6 || Math.Abs(pitch) > 1e-6) _onOrbitRotate(yaw, pitch);
            }
            _lastRotatePosition = pos;
            return;
        }

        _lastRotatePosition = null;
        if (ResolveController() is not { } controller) return;
        // 左键已由 _onOrbitRotate 绕模型中心转盘旋转；右键平移与普通悬停仍交由控制器处理。
        if (mouseDevice?.RightButton == MouseButtonState.Pressed) controller.MouseMove(pos, modifierKeys, ViewportController.MouseMoveMode.Panning);
        else controller.MouseMove(pos, modifierKeys);
    }

    /// <summary>响应鼠标滚轮缩放，Ctrl 键按下时步长缩小为十分之一。</summary>
    public void MouseWheel(Point pos, MouseWheel wheel, int delta, InputDevice device, ModifierKeys modifierKeys)
    {
        if (ResolveController() is not { } controller || delta == 0) return;
        _wasPressed = HasActiveMouseButton(device as MouseDevice);
        _onPointerInteraction?.Invoke(_wasPressed);
        if ((modifierKeys & ModifierKeys.Control) != 0) delta /= 10;
        if (wheel == Macad.Interaction.Panels.MouseWheel.Vertical) controller.Zoom(pos, delta / 200.0);
        else if (_onOrbitRotate is not null) _onOrbitRotate(delta / -50.0, 0.0);
        else controller.Rotate(delta / -50.0, 0.0, 0.0);
        controller.MouseMove(pos, modifierKeys);
    }

    /// <summary>记录按键按下起点，阻止左键触发 Macad 选中框并触发暂停自转回调。</summary>
    public void MouseDown(Point pos, MouseButton changedButton, int clickCount, MouseDevice mouseDevice, ModifierKeys modifierKeys)
    {
        var wasPressed = _wasPressed;
        _wasPressed = HasActiveMouseButton(mouseDevice) || changedButton is MouseButton.Left or MouseButton.Right or MouseButton.Middle;
        if (_wasPressed || wasPressed) _onPointerInteraction?.Invoke(_wasPressed);
        _lastRotatePosition = changedButton == MouseButton.Left && _onOrbitRotate is not null ? pos : null;
        // 左键只用于拖动旋转，不调用 ViewportController.MouseDown；同时同步指针位置供右键平移起算。
        ResolveController()?.MouseMove(pos, modifierKeys);
    }

    /// <summary>释放按键并清除拖拽旋转起点，仅在状态变化时通知交互结束。</summary>
    public void MouseUp(Point pos, MouseButton changedButton, MouseDevice mouseDevice, ModifierKeys modifierKeys)
    {
        var wasPressed = _wasPressed;
        _wasPressed = mouseDevice is not null && changedButton switch
        {
            MouseButton.Left => mouseDevice.RightButton == MouseButtonState.Pressed || mouseDevice.MiddleButton == MouseButtonState.Pressed,
            MouseButton.Right => mouseDevice.LeftButton == MouseButtonState.Pressed || mouseDevice.MiddleButton == MouseButtonState.Pressed,
            MouseButton.Middle => mouseDevice.LeftButton == MouseButtonState.Pressed || mouseDevice.RightButton == MouseButtonState.Pressed,
            _ => HasActiveMouseButton(mouseDevice),
        };
        if (wasPressed || _wasPressed) _onPointerInteraction?.Invoke(_wasPressed);
        _lastRotatePosition = null;
        ResolveController()?.MouseMove(pos, modifierKeys);
    }

    /// <summary>鼠标离开视口或操作取消时重置拖拽状态，避免空闲划过误暂停环绕。</summary>
    public void Cancel()
    {
        var wasPressed = _wasPressed;
        _wasPressed = false;
        _lastRotatePosition = null;
        // OnMouseLeave 会无条件调用 Cancel；仅在曾按住按键时通知结束，避免空闲划过误暂停自转。
        if (wasPressed) _onPointerInteraction?.Invoke(false);
        ResolveController()?.MouseMove(new Point(-1.0, -1.0));
    }

    /// <summary>判断任意鼠标键当前是否处于按下状态。</summary>
    static bool HasActiveMouseButton(MouseDevice? mouseDevice) =>
        mouseDevice is not null && (mouseDevice.LeftButton == MouseButtonState.Pressed || mouseDevice.RightButton == MouseButtonState.Pressed || mouseDevice.MiddleButton == MouseButtonState.Pressed);

    /// <summary>解析已注入或全局交互上下文中的视图控制器，供滚动和右键平移调用。</summary>
    ViewportController? ResolveController()
    {
        if (_viewportController is not null) return _viewportController;
        try { return _viewportController = InteractiveContext.Current?.ViewportController; }
        catch (Exception) { return null; }
    }
}
