using CommunityToolkit.Mvvm.ComponentModel;
using RobotSimulator.Services;

namespace RobotSimulator.Models
{
    /// <summary>
    /// 数字仿真模型的固定搭配；随宿主配置保存，软件启动时据此初始化三维控件。
    /// </summary>
    [Serializable]
    public class DigitalSimulationConfiguration : ObservableObject
    {
        private RobotModelKind _robotModel = SimulationDefaults.Robot;
        private ToolKind _toolModel = SimulationDefaults.Tool;
        private WorkKind _workModel = SimulationDefaults.Work;
        private RenderQuality _renderQuality = SimulationDefaults.RenderQuality;
        private bool _showBaseAxes = SimulationDefaults.ShowBaseCoordinates;
        private bool _showFlangeAxes = SimulationDefaults.ShowFlangeCoordinates;
        private bool _showTcpAxes = SimulationDefaults.ShowTcpCoordinates;
        private bool _showWeldBeam = true;
        private double _orbitSpeed = SimulationDefaults.OrbitSpeedDegreesPerSecond;
        private double _orbitAngle = SimulationDefaults.OrbitStartAngleDegrees;
        private double _orbitElevation = SimulationDefaults.OrbitElevationDegrees;
        private double _jointResponseFrequency = JointMotion.DefaultResponseFrequencyHz;
        private double _jointMaxSpeed = JointMotion.DefaultMaxSpeedDegreesPerSecond;
        private double _jointMaxAcceleration = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;
        private double _jointApplyRate = JointMotion.DefaultApplyRateHz;

        /// <summary>机器人型号，对应控件内的枚举。</summary>
        public RobotModelKind Robot_Model { get => _robotModel; set => SetProperty(ref _robotModel, value); }

        /// <summary>Tool 型号；未配置时使用第一个。</summary>
        public ToolKind Tool_Model { get => _toolModel; set => SetProperty(ref _toolModel, value); }

        /// <summary>工装型号；未配置时使用第一个。</summary>
        public WorkKind Work_Model { get => _workModel; set => SetProperty(ref _workModel, value); }

        /// <summary>MES 画质默认为高清档；极致档只在独立窗口使用，这里统一落到高清档。</summary>
        public RenderQuality Render_Quality
        {
            get => _renderQuality;
            set => SetProperty(ref _renderQuality, value == RenderQuality.Ultra ? RenderQuality.High : value);
        }

        /// <summary>是否显示机器人基坐标箭头。</summary>
        public bool Show_Base_Axes { get => _showBaseAxes; set => SetProperty(ref _showBaseAxes, value); }

        /// <summary>是否显示法兰坐标箭头。</summary>
        public bool Show_Flange_Axes { get => _showFlangeAxes; set => SetProperty(ref _showFlangeAxes, value); }

        /// <summary>是否显示 TCP 坐标箭头。</summary>
        public bool Show_Tcp_Axes { get => _showTcpAxes; set => SetProperty(ref _showTcpAxes, value); }

        /// <summary>焊接光显示总开关；开启后跟随机器人 $OUT[1] 状态，关闭时始终不显示。</summary>
        public bool Show_Weld_Beam { get => _showWeldBeam; set => SetProperty(ref _showWeldBeam, value); }

        /// <summary>相机环绕速度，度/秒；0 表示不旋转，默认加载完成后缓慢旋转。</summary>
        public double Orbit_Speed { get => _orbitSpeed; set => SetProperty(ref _orbitSpeed, value); }

        /// <summary>相机环绕起始方位角，单位度；-45 对应标准等轴测方向。</summary>
        public double Orbit_Angle { get => _orbitAngle; set => SetProperty(ref _orbitAngle, value); }

        /// <summary>相机环绕仰角，单位度；默认值对应标准等轴测方向。</summary>
        public double Orbit_Elevation { get => _orbitElevation; set => SetProperty(ref _orbitElevation, value); }

        /// <summary>关节跟随响应频率，单位 Hz；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Response_Frequency { get => _jointResponseFrequency; set => SetProperty(ref _jointResponseFrequency, value); }

        /// <summary>关节跟随最大显示速度，单位度/秒；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Max_Speed { get => _jointMaxSpeed; set => SetProperty(ref _jointMaxSpeed, value); }

        /// <summary>关节跟随最大显示加速度，单位度/秒²；通过 RobotViewerOptions 传给控件。</summary>
        public double Joint_Max_Acceleration { get => _jointMaxAcceleration; set => SetProperty(ref _jointMaxAcceleration, value); }

        /// <summary>三维关节位置刷新频率，单位 Hz；降低可减轻现场低配电脑的 UI 压力。</summary>
        public double Joint_Apply_Rate { get => _jointApplyRate; set => SetProperty(ref _jointApplyRate, value); }

        /// <summary>映射为三维视口消费的不可变参数快照。</summary>
        public RobotViewerOptions ToViewerOptions(bool weldActive = true) => new()
        {
            Robot = Robot_Model,
            Tool = Tool_Model,
            Work = Work_Model,
            RenderQuality = Render_Quality,
            ShowBaseCoordinates = Show_Base_Axes,
            ShowFlangeCoordinates = Show_Flange_Axes,
            ShowTcpCoordinates = Show_Tcp_Axes,
            ShowWeldBeam = Show_Weld_Beam && weldActive,
            OrbitSpeedDegreesPerSecond = Orbit_Speed,
            OrbitStartAngleDegrees = Orbit_Angle,
            OrbitElevationDegrees = Orbit_Elevation,
            JointResponseFrequencyHz = Joint_Response_Frequency,
            JointMaxSpeedDegreesPerSecond = Joint_Max_Speed,
            JointMaxAccelerationDegreesPerSecondSquared = Joint_Max_Acceleration,
            JointApplyRateHz = Joint_Apply_Rate,
        };
    }
}
