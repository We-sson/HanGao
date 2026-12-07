using CommunityToolkit.Mvvm.ComponentModel;
using RobotSimulator.Models;

namespace RobotSimulator.ViewModels;

/// <summary>单轴运行状态 UI 包装；底层规则与限幅由 <see cref="RobotJointState"/> 承担。</summary>
public sealed class JointViewModel : ObservableObject
{
    /// <summary>读取固定参数并初始化关联的纯领域单轴状态，index 从 0 开始。</summary>
    public JointViewModel(int index, JointConfiguration configuration)
        : this(new RobotJointState(index, configuration))
    {
    }

    /// <summary>基于现有 <see cref="RobotJointState"/> 构造界面绑定包装。</summary>
    public JointViewModel(RobotJointState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
    }

    /// <summary>关联的纯领域关节状态对象。</summary>
    public RobotJointState State { get; }

    /// <summary>当前角度改变时通知主 ViewModel 更新三维场景。</summary>
    public event EventHandler? StateChanged;

    /// <summary>0～5 的关节索引，与场景六轴顺序一致。</summary>
    public int Index => State.Index;

    /// <summary>模型关节名称，例如 J1。</summary>
    public string Name => State.Name;

    /// <summary>示教器轴名称，例如 A1。</summary>
    public string ControllerAxis => State.ControllerAxis;

    /// <summary>便于对应模型与示教器的显示名称。</summary>
    public string DisplayName => State.DisplayName;

    /// <summary>内嵌关节模型文件名。</summary>
    public string ModelFile => State.ModelFile;

    /// <summary>固定最小角度，单位度。</summary>
    public double Minimum => State.Minimum;

    /// <summary>固定最大角度，单位度。</summary>
    public double Maximum => State.Maximum;

    /// <summary>固定初始与复位角度，单位度。</summary>
    public double HomeAngle => State.HomeAngle;

    /// <summary>原始 CAD 姿态的参考角，单位度，运行时不可校准。</summary>
    public double ModelReferenceAngle => State.ModelReferenceAngle;

    /// <summary>固定旋转轴参考点的全局 X 坐标，单位 mm。</summary>
    public double AxisOriginX => State.AxisOriginX;

    /// <summary>固定旋转轴参考点的全局 Y 坐标，单位 mm。</summary>
    public double AxisOriginY => State.AxisOriginY;

    /// <summary>固定旋转轴参考点的全局 Z 坐标，单位 mm。</summary>
    public double AxisOriginZ => State.AxisOriginZ;

    /// <summary>固定旋转方向的 X 分量。</summary>
    public double AxisDirectionX => State.AxisDirectionX;

    /// <summary>固定旋转方向的 Y 分量。</summary>
    public double AxisDirectionY => State.AxisDirectionY;

    /// <summary>固定旋转方向的 Z 分量。</summary>
    public double AxisDirectionZ => State.AxisDirectionZ;

    /// <summary>滑块和输入框可修改的示教器角度，限制在固定行程内并拒绝非有限数值。</summary>
    public double Angle
    {
        get => State.Angle;
        set
        {
            if (!double.IsFinite(value)) return;
            var clamped = Math.Clamp(value, Minimum, Maximum);
            if (State.Angle.Equals(clamped)) return;
            State.Angle = clamped;
            OnPropertyChanged();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>在批量动画或复位直接改写 <see cref="State"/> 后通知绑定界面刷新显示。</summary>
    internal void NotifyAngleChanged() => OnPropertyChanged(nameof(Angle));
}
