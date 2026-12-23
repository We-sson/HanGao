using RobotSimulator.Models;
using RobotSimulator.Services;

namespace Robot_Info_Mes.Model;

/// <summary>用户通过“获取当前视角”保存的三维相机参数。</summary>
[Serializable]
public sealed class SavedCameraViewConfiguration
{
    /// <summary>相机眼睛 X 坐标。</summary>
    public double Eye_X { get; set; }
    /// <summary>相机眼睛 Y 坐标。</summary>
    public double Eye_Y { get; set; }
    /// <summary>相机眼睛 Z 坐标。</summary>
    public double Eye_Z { get; set; }
    /// <summary>目标焦点 X 坐标。</summary>
    public double Center_X { get; set; }
    /// <summary>目标焦点 Y 坐标。</summary>
    public double Center_Y { get; set; }
    /// <summary>目标焦点 Z 坐标。</summary>
    public double Center_Z { get; set; }
    /// <summary>相机上方向 X 分量。</summary>
    public double Up_X { get; set; }
    /// <summary>相机上方向 Y 分量。</summary>
    public double Up_Y { get; set; }
    /// <summary>相机上方向 Z 分量。</summary>
    public double Up_Z { get; set; } = 1.0;
    /// <summary>平行投影缩放比例。</summary>
    public double Scale { get; set; }

    /// <summary>从运行时相机视角快照创建可序列化配置。</summary>
    public static SavedCameraViewConfiguration FromState(CameraViewState s) => new()
    {
        Eye_X = s.EyeX, Eye_Y = s.EyeY, Eye_Z = s.EyeZ,
        Center_X = s.CenterX, Center_Y = s.CenterY, Center_Z = s.CenterZ,
        Up_X = s.UpX, Up_Y = s.UpY, Up_Z = s.UpZ, Scale = s.Scale,
    };

    /// <summary>在分量均有限且缩放有效时还原相机视角，否则返回 null。</summary>
    public CameraViewState? ToState()
    {
        double[] values = [Eye_X, Eye_Y, Eye_Z, Center_X, Center_Y, Center_Z, Up_X, Up_Y, Up_Z, Scale];
        return values.All(double.IsFinite) && Scale > 0 && Up_X * Up_X + Up_Y * Up_Y + Up_Z * Up_Z > 1e-9
            ? new CameraViewState(Eye_X, Eye_Y, Eye_Z, Center_X, Center_Y, Center_Z, Up_X, Up_Y, Up_Z, Scale)
            : null;
    }
}

/// <summary>Client 端三维数字仿真的持久化配置模型。</summary>
[Serializable]
public partial class DigitalSimulationConfiguration : ObservableObject
{
    /// <summary>初始化带默认机器人/工装/显示与动力学参数的仿真配置。</summary>
    public DigitalSimulationConfiguration()
    {
        Robot_Model = SimulationDefaults.Robot;
        Tool_Model = ModelCatalog.FirstTool;
        Work_Model = SimulationDefaults.Work;
        Show_Base_Axes = SimulationDefaults.ShowBaseCoordinates;
        Show_Flange_Axes = SimulationDefaults.ShowFlangeCoordinates;
        Show_Tcp_Axes = SimulationDefaults.ShowTcpCoordinates;
        Show_Weld_Beam = true;
        Show_Weld_Trail = SimulationDefaults.ShowWeldTrail;
        Use_Perspective_Camera = SimulationDefaults.CameraProjection == CameraProjectionMode.Perspective;
        Orbit_Speed = SimulationDefaults.OrbitSpeedDegreesPerSecond;
        Joint_Response_Frequency = JointMotion.DefaultResponseFrequencyHz;
        Joint_Max_Speed = JointMotion.DefaultMaxSpeedDegreesPerSecond;
        Joint_Max_Acceleration = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;
        Joint_Apply_Rate = JointMotion.DefaultApplyRateHz;
    }

    /// <summary>机器人型号。</summary>
    [ObservableProperty] public partial RobotModelKind Robot_Model { get; set; }

    /// <summary>焊枪工具型号。</summary>
    [XmlIgnore]
    public ToolKind Tool_Model { get; set => SetProperty(ref field, ModelCatalog.NormalizeTool(value)); } = ModelCatalog.FirstTool;

    /// <summary>Tool 型号 XML 容错序列化代理。</summary>
    [XmlElement("Tool_Model")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Tool_Model_Xml { get => Tool_Model.ToString(); set => Tool_Model = ModelCatalog.ParseToolOrFirst(value); }

    /// <summary>工装夹具型号。</summary>
    [ObservableProperty] public partial WorkKind Work_Model { get; set; }

    /// <summary>三维画质档位（排除极致档）。</summary>
    public RenderQuality Render_Quality { get; set => SetProperty(ref field, value == RenderQuality.Ultra ? RenderQuality.Performance : value); } = SimulationDefaults.RenderQuality;

    /// <summary>是否显示机器人基坐标箭头。</summary>
    [ObservableProperty] public partial bool Show_Base_Axes { get; set; }

    /// <summary>是否显示法兰坐标箭头。</summary>
    [ObservableProperty] public partial bool Show_Flange_Axes { get; set; }

    /// <summary>是否显示 TCP 坐标箭头。</summary>
    [ObservableProperty] public partial bool Show_Tcp_Axes { get; set; }

    /// <summary>是否允许显示三维激光焊接光束。</summary>
    [ObservableProperty] public partial bool Show_Weld_Beam { get; set; }

    /// <summary>是否记录并显示三维冷却焊道痕迹。</summary>
    [ObservableProperty] public partial bool Show_Weld_Trail { get; set; }

    /// <summary>相机环绕旋转速度（度/秒）。</summary>
    [ObservableProperty] public partial double Orbit_Speed { get; set; }

    /// <summary>是否启用 26° 长焦透视投影。</summary>
    [ObservableProperty] public partial bool Use_Perspective_Camera { get; set; }

    /// <summary>已保存的自定义相机视角参数。</summary>
    [ObservableProperty] public partial SavedCameraViewConfiguration? Camera_View { get; set; }

    /// <summary>关节跟随响应频率（Hz）。</summary>
    [ObservableProperty] public partial double Joint_Response_Frequency { get; set; }

    /// <summary>关节跟随最大角速度（度/秒）。</summary>
    [ObservableProperty] public partial double Joint_Max_Speed { get; set; }

    /// <summary>关节跟随最大角加速度（度/秒²）。</summary>
    [ObservableProperty] public partial double Joint_Max_Acceleration { get; set; }

    /// <summary>三维关节姿态刷新率（Hz）。</summary>
    [ObservableProperty] public partial double Joint_Apply_Rate { get; set; }

    /// <summary>工装 X 轴偏移（mm）。</summary>
    public double Work_Offset_X { get; set => SetFinite(ref field, value); }

    /// <summary>工装 Y 轴偏移（mm）。</summary>
    public double Work_Offset_Y { get; set => SetFinite(ref field, value); }

    /// <summary>工装 Z 轴偏移（mm）。</summary>
    public double Work_Offset_Z { get; set => SetFinite(ref field, value); }

    /// <summary>工装绕 Z 轴旋转（度）。</summary>
    public double Work_Offset_A { get; set => SetFinite(ref field, value); }

    /// <summary>工装绕 Y 轴旋转（度）。</summary>
    public double Work_Offset_B { get; set => SetFinite(ref field, value); }

    /// <summary>工装绕 X 轴旋转（度）。</summary>
    public double Work_Offset_C { get; set => SetFinite(ref field, value); }

    /// <summary>仅当输入为有限实数时更新工装位姿数值并触发变更通知。</summary>
    private void SetFinite(ref double target, double value)
    {
        if (double.IsFinite(value)) SetProperty(ref target, value);
    }

    /// <summary>投影为三维视口控件使用的不可变配置快照。</summary>
    public RobotViewerOptions ToViewerOptions(bool weldActive = true) => new()
    {
        Robot = Robot_Model, Tool = Tool_Model, Work = Work_Model,
        WorkPose = new PoseConfiguration { X = Work_Offset_X, Y = Work_Offset_Y, Z = Work_Offset_Z, A = Work_Offset_A, B = Work_Offset_B, C = Work_Offset_C },
        RenderQuality = Render_Quality,
        ShowBaseCoordinates = Show_Base_Axes, ShowFlangeCoordinates = Show_Flange_Axes, ShowTcpCoordinates = Show_Tcp_Axes,
        ShowWeldBeam = Show_Weld_Beam && weldActive, ShowWeldTrail = Show_Weld_Trail, IsWelding = weldActive,
        OrbitSpeedDegreesPerSecond = Orbit_Speed,
        CameraProjection = Use_Perspective_Camera ? CameraProjectionMode.Perspective : CameraProjectionMode.Orthographic,
        CameraView = Camera_View?.ToState(),
        JointResponseFrequencyHz = Joint_Response_Frequency, JointMaxSpeedDegreesPerSecond = Joint_Max_Speed,
        JointMaxAccelerationDegreesPerSecondSquared = Joint_Max_Acceleration, JointApplyRateHz = Joint_Apply_Rate,
    };
}
