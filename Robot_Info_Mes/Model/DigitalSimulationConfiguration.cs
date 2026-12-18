using System.ComponentModel;
using System.Xml.Serialization;
using PropertyChanged;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace Robot_Info_Mes.Model
{
    /// <summary>
    /// 持久化保存的三维正交相机位姿与缩放快照，解决不同车型/工装视觉权重差异带来的默认构图偏差。
    /// </summary>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public sealed class SavedCameraViewConfiguration
    {
        /// <summary>相机观察点 X 坐标。</summary>
        public double Eye_X { get; set; }

        /// <summary>相机观察点 Y 坐标。</summary>
        public double Eye_Y { get; set; }

        /// <summary>相机观察点 Z 坐标。</summary>
        public double Eye_Z { get; set; }

        /// <summary>相机观察焦点 X 坐标。</summary>
        public double Center_X { get; set; }

        /// <summary>相机观察焦点 Y 坐标。</summary>
        public double Center_Y { get; set; }

        /// <summary>相机观察焦点 Z 坐标。</summary>
        public double Center_Z { get; set; }

        /// <summary>相机上方向 X 分量。</summary>
        public double Up_X { get; set; }

        /// <summary>相机上方向 Y 分量。</summary>
        public double Up_Y { get; set; }

        /// <summary>相机上方向 Z 分量。</summary>
        public double Up_Z { get; set; } = 1.0;

        /// <summary>正交视图纵深缩放尺度。</summary>
        public double Scale { get; set; }

        /// <summary>从运行时相机快照构造可序列化配置节点。</summary>
        public static SavedCameraViewConfiguration FromState(CameraViewState state) => new()
        {
            Eye_X = state.EyeX,
            Eye_Y = state.EyeY,
            Eye_Z = state.EyeZ,
            Center_X = state.CenterX,
            Center_Y = state.CenterY,
            Center_Z = state.CenterZ,
            Up_X = state.UpX,
            Up_Y = state.UpY,
            Up_Z = state.UpZ,
            Scale = state.Scale,
        };

        /// <summary>还原并校验为运行时不可变相机快照；数值损坏或退化时返回 null。</summary>
        public CameraViewState? ToState()
        {
            var state = new CameraViewState(
                Eye_X, Eye_Y, Eye_Z,
                Center_X, Center_Y, Center_Z,
                Up_X, Up_Y, Up_Z,
                Scale);
            return state.IsValid() ? state : null;
        }
    }

    /// <summary>
    /// 数字仿真模型的固定搭配；随宿主配置保存，软件启动时据此初始化三维控件。
    /// 统一使用 Fody <see cref="AddINotifyPropertyChangedInterfaceAttribute"/> 自动织入属性通知，与其余 MES Model 保持一致。
    /// </summary>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class DigitalSimulationConfiguration
    {
        private ToolKind _toolModel = ModelCatalog.FirstTool;
        private RenderQuality _renderQuality = SimulationDefaults.RenderQuality;
        private double _workOffsetX;
        private double _workOffsetY;
        private double _workOffsetZ;
        private double _workOffsetA;
        private double _workOffsetB;
        private double _workOffsetC;

        /// <summary>初始化具有默认装配与视口参数的配置实例。</summary>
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

        /// <summary>机器人型号，对应控件内的枚举。</summary>
        public RobotModelKind Robot_Model { get; set; }

        /// <summary>Tool 型号；未配置或枚举值无效时默认使用第一项。</summary>
        [XmlIgnore]
        public ToolKind Tool_Model
        {
            get => _toolModel;
            set => _toolModel = ModelCatalog.NormalizeTool(value);
        }

        /// <summary>Tool 型号 XML 序列化代理；读取不到或枚举名称错误时默认使用第一项。</summary>
        [XmlElement("Tool_Model")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        [DoNotNotify]
        public string Tool_Model_Xml
        {
            get => Tool_Model.ToString();
            set => Tool_Model = ModelCatalog.ParseToolOrFirst(value);
        }

        /// <summary>工装型号；未配置时使用第一个。</summary>
        public WorkKind Work_Model { get; set; }

        /// <summary>MES 画质默认为高清档，支持切换至写实机械（PBR 材质/阴影）档；极致档只在独立窗口使用。</summary>
        public RenderQuality Render_Quality
        {
            get => _renderQuality;
            set => _renderQuality = value == RenderQuality.Ultra ? RenderQuality.Performance : value;
        }

        /// <summary>是否显示机器人基坐标箭头。</summary>
        public bool Show_Base_Axes { get; set; }

        /// <summary>是否显示法兰坐标箭头。</summary>
        public bool Show_Flange_Axes { get; set; }

        /// <summary>是否显示 TCP 坐标箭头。</summary>
        public bool Show_Tcp_Axes { get; set; }

        /// <summary>焊接光显示开关；开启后配合通信“焊接开关”与机器人焊接信号显示光束，关闭时始终不显示焊接光。</summary>
        public bool Show_Weld_Beam { get; set; }

        /// <summary>焊接痕迹显示开关；开启后在激光焦点留下余温冷却 3D 焊道，关闭时隐藏并停止记录。</summary>
        public bool Show_Weld_Trail { get; set; }

        /// <summary>相机环绕速度，度/秒；0 表示不旋转，默认加载完成后缓慢旋转。</summary>
        public double Orbit_Speed { get; set; }

        /// <summary>是否启用 26° 长焦透视投影；关闭时使用经典工程正交投影。</summary>
        public bool Use_Perspective_Camera { get; set; }

        /// <summary>已保存的自定义三维视角位置与缩放；为空时软件打开按模型自适应居中显示。</summary>
        public SavedCameraViewConfiguration? Camera_View { get; set; }

        /// <summary>关节跟随响应频率，单位 Hz；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Response_Frequency { get; set; }

        /// <summary>关节跟随最大显示速度，单位度/秒；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Max_Speed { get; set; }

        /// <summary>关节跟随最大显示加速度，单位度/秒²；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Max_Acceleration { get; set; }

        /// <summary>三维关节位置刷新频率，单位 Hz；降低可减轻现场低配电脑的 UI 压力。</summary>
        public double Joint_Apply_Rate { get; set; }

        /// <summary>工装相对机器人基坐标系的 X 轴偏移，单位 mm；切换任意工装时均自动应用。</summary>
        public double Work_Offset_X
        {
            get => _workOffsetX;
            set { if (double.IsFinite(value)) _workOffsetX = value; }
        }

        /// <summary>工装相对机器人基坐标系的 Y 轴偏移，单位 mm；切换任意工装时均自动应用。</summary>
        public double Work_Offset_Y
        {
            get => _workOffsetY;
            set { if (double.IsFinite(value)) _workOffsetY = value; }
        }

        /// <summary>工装相对机器人基坐标系的 Z 轴偏移，单位 mm；切换任意工装时均自动应用。</summary>
        public double Work_Offset_Z
        {
            get => _workOffsetZ;
            set { if (double.IsFinite(value)) _workOffsetZ = value; }
        }

        /// <summary>工装相对机器人基坐标系绕 Z 轴旋转（A），单位度；切换任意工装时均自动应用。</summary>
        public double Work_Offset_A
        {
            get => _workOffsetA;
            set { if (double.IsFinite(value)) _workOffsetA = value; }
        }

        /// <summary>工装相对机器人基坐标系绕 Y 轴旋转（B），单位度；切换任意工装时均自动应用。</summary>
        public double Work_Offset_B
        {
            get => _workOffsetB;
            set { if (double.IsFinite(value)) _workOffsetB = value; }
        }

        /// <summary>工装相对机器人基坐标系绕 X 轴旋转（C），单位度；切换任意工装时均自动应用。</summary>
        public double Work_Offset_C
        {
            get => _workOffsetC;
            set { if (double.IsFinite(value)) _workOffsetC = value; }
        }

        /// <summary>映射为三维视口消费的不可变参数快照。</summary>
        public RobotViewerOptions ToViewerOptions(bool weldActive = true) => new()
        {
            Robot = Robot_Model,
            Tool = Tool_Model,
            Work = Work_Model,
            WorkPose = new PoseConfiguration
            {
                X = Work_Offset_X,
                Y = Work_Offset_Y,
                Z = Work_Offset_Z,
                A = Work_Offset_A,
                B = Work_Offset_B,
                C = Work_Offset_C,
            },
            RenderQuality = Render_Quality,
            ShowBaseCoordinates = Show_Base_Axes,
            ShowFlangeCoordinates = Show_Flange_Axes,
            ShowTcpCoordinates = Show_Tcp_Axes,
            ShowWeldBeam = Show_Weld_Beam && weldActive,
            ShowWeldTrail = Show_Weld_Trail,
            IsWelding = weldActive,
            OrbitSpeedDegreesPerSecond = Orbit_Speed,
            CameraProjection = Use_Perspective_Camera ? CameraProjectionMode.Perspective : CameraProjectionMode.Orthographic,
            CameraView = Camera_View?.ToState(),
            JointResponseFrequencyHz = Joint_Response_Frequency,
            JointMaxSpeedDegreesPerSecond = Joint_Max_Speed,
            JointMaxAccelerationDegreesPerSecondSquared = Joint_Max_Acceleration,
            JointApplyRateHz = Joint_Apply_Rate,
        };
    }
}
