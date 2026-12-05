using RobotSimulator.Models;
using RobotSimulator.ViewModels;

namespace RobotSimulator.Services;

/// <summary>界面可选择的标准相机视角；不改变机器人关节角度。</summary>
public enum RobotView
{
    /// <summary>同时观察三个方向的等轴测视图。</summary>
    Isometric,
    /// <summary>从正面观察机器人。</summary>
    Front,
    /// <summary>从上方观察机器人。</summary>
    Top
}

/// <summary>ViewModel 操作三维场景的接口，隔开界面状态与渲染控件，便于独立测试。</summary>
public interface IRobotSceneService : IDisposable
{
    /// <summary>初始化背景、视角立方体等显示设置；只在渲染控件就绪后调用。</summary>
    void InitializeViewport();
    /// <summary>用户是否正在三维视口内按住鼠标调整视角；此时自动运动应暂停让路。</summary>
    bool IsUserAdjustingView { get; }
    /// <summary>只加载机器人基座及六轴，固定参数只能来自内置机器人配置。</summary>
    Task LoadRobotAsync(RobotConfiguration configuration, string modelId, IProgress<RobotLoadProgress>? progress = null);
    /// <summary>独立加载并替换 Tool，不重新读取机器人，也不重置关节姿态。</summary>
    Task LoadToolAsync(string toolId, ToolConfiguration configuration, IProgress<RobotLoadProgress>? progress = null);
    /// <summary>独立替换基坐标下的工装，保留机器人及 Tool。</summary>
    Task LoadWorkAsync(string workId, WorkConfiguration configuration, IProgress<RobotLoadProgress>? progress = null);
    /// <summary>批量应用全部关节角度，最后统一刷新一帧，供复位和动画使用。</summary>
    void ApplyAll(IEnumerable<JointViewModel> joints);
    /// <summary>应用单个关节的角度或轴参数变化，同时让所有下游零件随动。</summary>
    void ApplyJoint(JointViewModel joint);
    /// <summary>独立控制基坐标、法兰和 TCP 箭头的显示，不改变模型位置。</summary>
    void SetCoordinateVisibility(bool showBase, bool showFlange, bool showTcp);
    /// <summary>独立控制 TCP 焊接光的显示，不改变 Tool 或坐标轴。</summary>
    void SetWeldBeamVisible(bool show);
    /// <summary>控制激光焦点 3D 立体焊道的显示开关与出光记录态。</summary>
    void SetWeldTrailState(bool show, bool welding);
    /// <summary>清空当前 3D 焊接痕迹。</summary>
    void ClearWeldTrail();
    /// <summary>更新相对于法兰的 TCP 坐标轴；不重新解析或移动 Tool 几何。</summary>
    void SetToolTcp(PoseConfiguration pose);
    /// <summary>整体调整工装相对于机器人基坐标的安装位置。</summary>
    void SetWorkPose(PoseConfiguration pose);
    /// <summary>停止自转并切换标准相机视角，将整个模型适配到窗口。</summary>
    void SetView(RobotView view);
    /// <summary>调整相机缩放，使机器人整体位于视图内。</summary>
    void ZoomAll();
    /// <summary>设置相机绕模型中心环绕的速度（度/秒）、起始方位角和仰角；速度为 0 时不旋转。</summary>
    void SetOrbit(double speedDegreesPerSecond, double startAngleDegrees, double elevationDegrees);
    /// <summary>应用视口的抗锯齿、灯光着色和渲染分辨率档位。</summary>
    void SetRenderQuality(RenderQuality quality);
}
